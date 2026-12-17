using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace GameLobby;

internal sealed class Tunnel(SessionLog log, string? engineDirectory = null) : IAsyncDisposable
{
    private sealed record CoreProcess(Process Process, IPEndPoint Portal, string InstanceName,
        IPAddress? HostAddress, Task<int> Exit)
    {
        public CancellationTokenSource Queries { get; } = new();
        public List<Task> PendingQueries { get; } = [];
    }

    private const int MaxStartAttempts = 5;
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(5);
    private static readonly string[] LogTopics = ["broadcast", "WinDivert", "error", "failed", "conflict", "timeout", "panic"];
    // The lobby serializes start, query submission and stop. Each exit task belongs to one child process.
    private CoreProcess? core;
    private string? sessionDirectory;
    public HostNetwork.Binding[] InitialBindings { get; private set; } = [];

    public bool HasCore => core != null;
    public IPAddress? HostAddress => core?.HostAddress;
    public Task<int> Exited => core?.Exit ?? throw new InvalidOperationException("联机内核尚未启动。");

    private ProcessStartInfo Tool(string file, params string[] args)
    {
        string directory = sessionDirectory ?? throw new InvalidOperationException("未准备联机内核。");
        string path = Path.Combine(directory, file);
        if (!File.Exists(path))
            throw new FileNotFoundException($"缺少 {file}。请将 EasyTier 安装到 {directory}。");
        var info = new ProcessStartInfo(path)
        {
            WorkingDirectory = directory,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (string arg in args) info.ArgumentList.Add(arg);
        return info;
    }

    public async Task StartAsync(Room room, bool hosting, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (core != null) throw new InvalidOperationException("请先离开当前房间。");

        sessionDirectory = engineDirectory ?? EngineBundle.Locate();
        InitialBindings = HostNetwork.Capture();
        var address = hosting ? HostNetwork.Choose(InitialBindings.Select(b => (b.Address, b.Prefix)).ToArray()) : null;
        log.Write("引导节点 " + room.Bootstrap);
        if (address != null) log.Write($"房主虚拟网卡申请地址 {address}/24");

        for (int attempt = 1; attempt <= MaxStartAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await TryStartAsync(room, hosting, address, cancellationToken).ConfigureAwait(false)) return;
            if (attempt == MaxStartAttempts) break;

            log.Write($"内核监听端口已占用（第 {attempt} 次），正在重试。");
            await Task.Delay(100 << (attempt - 1), cancellationToken).ConfigureAwait(false);
        }
        throw new InvalidOperationException($"内核监听端口连续 {MaxStartAttempts} 次绑定失败，请稍后重试。");
    }

    // Exercise the packaged core and CLI using only their loopback RPC endpoint.
    public async Task CheckEngineAsync(CancellationToken cancellationToken)
    {
        sessionDirectory = engineDirectory ?? EngineBundle.Locate();
        var room = Room.Create(Games.GameProfile.All[0], "tcp://127.0.0.1:1");
        var ip = IPAddress.Parse("10.126.126.1");
        if (!await TryStartAsync(room, true, ip, cancellationToken, isolated: true))
            throw new IOException("内核自检端口冲突。");
        var report = await Query("peer", json =>
            NetworkReport.ReadPeers(json).Nodes.Any(n => n.Local && n.Ip == ip.ToString()) ? "ok" : "");
        if (report != "ok") throw new InvalidDataException("内核自检未返回本机节点。");
        await StopAsync();
    }

    private async Task<bool> TryStartAsync(Room room, bool hosting, IPAddress? address,
        CancellationToken cancellationToken, bool isolated = false)
    {
        IPEndPoint portal;
        int fakeTcpPort;
        using (var rpcProbe = new TcpListener(IPAddress.Loopback, 0))
        using (var fakeTcpProbe = new TcpListener(isolated ? IPAddress.Loopback : IPAddress.Any, 0))
        {
            rpcProbe.Start();
            fakeTcpProbe.Start();
            portal = (IPEndPoint)rpcProbe.LocalEndpoint;
            fakeTcpPort = ((IPEndPoint)fakeTcpProbe.LocalEndpoint).Port;
        }

        string instanceName = $"game-lobby-{Guid.NewGuid():N}";
        var info = Tool("easytier-core.exe", "--network-name", room.Network, "--instance-name", instanceName,
            "--rpc-portal", portal.ToString(), "--console-log-level", "warn", "--dhcp", hosting ? "false" : "true");
        if (isolated)
        {
            foreach (var key in info.Environment.Keys.Where(k => k.StartsWith("ET_", StringComparison.OrdinalIgnoreCase)).ToArray())
                info.Environment.Remove(key);
            foreach (string arg in new[] { "--no-tun", "--use-smoltcp", "--no-listener", "--private-mode", "true",
                "--disable-upnp", "--disable-p2p", "--disable-ipv6", "--stun-servers", "--stun-servers-v6" })
                info.ArgumentList.Add(arg);
        }
        else
        {
            // EasyTier advertises the configured FakeTCP port verbatim, even when it is zero.
            foreach (string arg in new[] { "--listeners", $"faketcp:{fakeTcpPort}", "tcp:0", "udp:0", "wg:0",
                "quic:0", "ws:0", "wss:0", "--peers", room.Bootstrap })
                info.ArgumentList.Add(arg);
            if (room.Game.RelayBroadcast) info.ArgumentList.Add("--enable-udp-broadcast-relay");
        }
        if (address != null)
        {
            info.ArgumentList.Add("--hostname");
            info.ArgumentList.Add(NetworkReport.HostPrefix + Environment.MachineName);
            info.ArgumentList.Add("--ipv4");
            info.ArgumentList.Add($"{address}/24");
        }
        info.Environment["ET_NETWORK_SECRET"] = room.Secret;

        var process = new Process { StartInfo = info };
        bool listenFailed = false, portInUse = false;
        process.OutputDataReceived += (_, e) => LogEngineMessage(e.Data);
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data is not { } line) return;
            listenFailed |= line.Contains("failed to listen", StringComparison.OrdinalIgnoreCase);
            portInUse |= line.Contains("AddrInUse", StringComparison.Ordinal) ||
                line.Contains("os error 10048", StringComparison.Ordinal) ||
                line.Contains("address already in use", StringComparison.OrdinalIgnoreCase);
            LogEngineMessage(line);
        };

        bool started = false;
        bool keepProcess = false;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            started = process.Start();
            if (!started) throw new InvalidOperationException("无法启动 EasyTier 内核。");
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            var exit = ReadExitCodeAsync(process);
            core = new CoreProcess(process, portal, instanceName, address, exit);

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            var ready = WaitForPortalAsync(portal, instanceName, deadline.Token);
            if (await Task.WhenAny(ready, exit).ConfigureAwait(false) == exit)
                deadline.Cancel();

            try { await ready.ConfigureAwait(false); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) when (exit.IsCompleted) { }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested)
            {
                throw new TimeoutException("内核管理接口启动超时，请查看诊断日志。");
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (exit.IsCompleted)
            {
                int code = await exit.ConfigureAwait(false);
                // WaitForExitAsync drains the redirected logs before we classify the failure.
                if (listenFailed && portInUse) return false;
                throw new InvalidOperationException($"EasyTier 启动时已退出（{code}），请查看诊断日志。");
            }

            keepProcess = true;
            return true;
        }
        finally
        {
            if (!keepProcess && core != null)
                await StopAsync().ConfigureAwait(false);
            else if (!keepProcess)
            {
                try { if (started) Kill(process); }
                finally { process.Dispose(); }
            }
        }
    }

    private async Task WaitForPortalAsync(IPEndPoint portal, string instanceName, CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // Wait for the TCP listener before launching a CLI process.
                using (var client = new TcpClient(AddressFamily.InterNetwork))
                    await client.ConnectAsync(portal, cancellationToken).ConfigureAwait(false);
                // A successful query must address the instance started for this room.
                await QueryAsync(portal, instanceName, "peer", cancellationToken).ConfigureAwait(false);
                return;
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.ConnectionRefused) { }
            catch (InvalidOperationException) { } // The listener can precede instance registration.
            catch (TimeoutException) { }
            await Task.Delay(150, cancellationToken).ConfigureAwait(false);
        }
    }

    private void LogEngineMessage(string? line)
    {
        if (string.IsNullOrWhiteSpace(line)) return;
        foreach (string topic in LogTopics)
        {
            if (!line.Contains(topic, StringComparison.OrdinalIgnoreCase)) continue;
            log.Write("内核 " + line);
            break;
        }
    }

    public Task<string> Query(string command, Func<string, string> render)
    {
        // Capture this room before queueing work. A later room must never receive its queries.
        var run = core ?? throw new InvalidOperationException("联机内核尚未启动。");
        var token = run.Queries.Token;
        var query = Task.Run(async () =>
        {
            string json = await QueryAsync(run.Portal, run.InstanceName, command, token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            return render(json);
        }, token);
        run.PendingQueries.RemoveAll(task => task.IsCompleted);
        run.PendingQueries.Add(query);
        return query;
    }

    private async Task<string> QueryAsync(IPEndPoint portal, string instanceName, string command, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var info = Tool("easytier-cli.exe", "-p", portal.ToString(), "-n", instanceName, "-o", "json", command);
        using var cli = Process.Start(info) ?? throw new InvalidOperationException("无法启动节点查询。");
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(5));
        var output = cli.StandardOutput.ReadToEndAsync(deadline.Token);
        var error = cli.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await cli.WaitForExitAsync(deadline.Token).ConfigureAwait(false);
            string result = (await output.ConfigureAwait(false)).Trim();
            string failure = SessionLog.Redact((await error.ConfigureAwait(false)).Trim());
            if (cli.ExitCode != 0) throw new InvalidOperationException("尚未取得节点信息。 " + failure);
            if (result.Length == 0) throw new InvalidDataException($"内核 {command} 查询返回空响应。" + failure);
            return result;
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested)
        {
            Kill(cli);
            await cli.WaitForExitAsync().WaitAsync(StopTimeout).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            throw new TimeoutException("节点查询超时，可稍后重试。");
        }
    }

    private static async Task<int> ReadExitCodeAsync(Process process)
    {
        await process.WaitForExitAsync().ConfigureAwait(false);
        return process.ExitCode;
    }

    private static void Kill(Process process)
    {
        try { process.Kill(entireProcessTree: true); }
        catch (Exception e) when ((e is InvalidOperationException or Win32Exception) && process.HasExited) { }
    }

    public async Task StopAsync()
    {
        var run = core;
        if (run == null) return;
        run.Queries.Cancel();
        // Keep the handle on failure so the caller can retry without orphaning the process.
        if (!run.Process.HasExited)
            await Task.Run(() => Kill(run.Process)).ConfigureAwait(false);
        // Don't let the window close while a cancelled CLI is still cleaning up.
        var drained = Task.WhenAll(run.PendingQueries.Append(run.Exit));
        try { await drained.WaitAsync(StopTimeout).ConfigureAwait(false); }
        catch (Exception) when (drained.IsCompleted && run.Process.HasExited)
        {
            // Query cancellation/failures are already observed by their callers.
            if (run.Exit.IsFaulted) log.Write("联机内核已停止，未能读取退出状态。");
        }
        core = null;
        run.Process.Dispose();
        run.Queries.Dispose();
    }

    public ValueTask DisposeAsync() => new(StopAsync());
}
