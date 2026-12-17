using System.Net;
using System.Net.Sockets;
using GameLobby;

internal static class TunnelChecks
{
    // Run the test apphost under the two tool names so no real virtual adapter is required.
    public static async Task RunToolAsync(string[] args)
    {
        if (args[0] == "-p")
        {
            if (args[^1] == "stats")
            {
                File.WriteAllText("query-started", "");
                await Task.Delay(TimeSpan.FromSeconds(20));
            }
            Console.WriteLine("[]");
            return;
        }

        if (File.Exists("stall"))
        {
            File.WriteAllText("starting", "");
            await Task.Delay(TimeSpan.FromSeconds(20));
            return;
        }
        var portal = IPEndPoint.Parse(args[Array.IndexOf(args, "--rpc-portal") + 1]);
        using var listener = new TcpListener(portal);
        listener.Start();
        await Task.Delay(TimeSpan.FromSeconds(20));
    }

    public static async Task RunAsync(Room room)
    {
        var folder = Directory.CreateTempSubdirectory("GameLobby-tunnel-");
        string PathInTest(string name) => Path.Combine(folder.FullName, name);
        async Task WaitForFileAsync(string name)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            while (!File.Exists(PathInTest(name))) await Task.Delay(20, timeout.Token);
        }

        try
        {
            string app = Path.Combine(AppContext.BaseDirectory, "RoomChecks");
            foreach (string suffix in new[] { ".dll", ".deps.json", ".runtimeconfig.json" })
                File.Copy(app + suffix, PathInTest("RoomChecks" + suffix));
            foreach (string tool in new[] { "easytier-core.exe", "easytier-cli.exe" })
                File.Copy(OperatingSystem.IsWindows() ? app + ".exe" : app, PathInTest(tool));

            await using var tunnel = new Tunnel(new SessionLog(folder.FullName), folder.FullName);
            File.WriteAllText(PathInTest("stall"), "");
            using var cancel = new CancellationTokenSource();
            var starting = tunnel.StartAsync(room, false, cancel.Token);
            await WaitForFileAsync("starting");
            var exit = tunnel.Exited;
            cancel.Cancel();
            try
            {
                await starting.WaitAsync(TimeSpan.FromSeconds(5));
                throw new Exception("A cancelled tunnel startup must not complete successfully");
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
            if (tunnel.HasCore || !exit.IsCompletedSuccessfully)
                throw new Exception("Cancelling startup left a child process behind");

            File.Delete(PathInTest("stall"));
            await tunnel.StartAsync(room, false, CancellationToken.None);
            if (await tunnel.Query("peer", json => NetworkReport.ReadPeers(json).Summary) != NetworkReport.ReadPeers("[]").Summary)
                throw new Exception("A new room should be queryable after startup cancellation");
            var pending = tunnel.Query("stats", text => text);
            await WaitForFileAsync("query-started");
            await tunnel.StopAsync().WaitAsync(TimeSpan.FromSeconds(8));
            if (tunnel.HasCore || !pending.IsCanceled)
                throw new Exception("Leaving must drain the active query before returning");
            await tunnel.StopAsync();
            Console.WriteLine("Cancelled engine startup, restart, pending CLI shutdown and repeated stop passed.");
        }
        finally { folder.Delete(recursive: true); }
    }
}
