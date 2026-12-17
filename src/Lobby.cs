using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using GameLobby.Games;
using Microsoft.Win32;

namespace GameLobby;

public partial class Lobby : Window
{
    private readonly SessionLog log = new(Path.Combine(Environment.GetFolderPath(
        Environment.SpecialFolder.LocalApplicationData), "EasyTierGameLobby", "Logs"));
    private readonly Tunnel tunnel;
    private static readonly TimeSpan ForegroundInterval = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan MinimizedInterval = TimeSpan.FromSeconds(12);
    private readonly DispatcherTimer timer = new() { Interval = ForegroundInterval };
    private GameProfile selectedGame = GameProfile.All[0];
    private Room? currentRoom;
    private System.Net.IPAddress? verifiedAddress;
    private string customBootstrap = "";
    private string lastPeerReport = "";
    private int generation;
    private CancellationTokenSource? startCancellation;
    private bool starting => startCancellation != null;
    private bool inspecting, refreshAfterInspection, readingDiagnostics, stopping, closeAfterRoom, revealed;
    private long nextDiagnostics;
    private bool diagnosticsOpen => diagnosticsPage.Visibility == Visibility.Visible;

    public Lobby() : this(null) { }

    internal Lobby(UpdateInstallation? installation, GitHubUpdates? source = null)
    {
        tunnel = new(log);
        InitializeComponent();
        InitializeChat();
        InitializeAppearance();
        InitializeUpdates(installation, source);
        gameName.Text = selectedGame.Name;
        games.Click += (_, _) => OpenGames();
        host.Click += (_, _) => _ = RunActionAsync(() => StartRoomAsync(true), "创建房间失败");
        join.Click += (_, _) => _ = RunActionAsync(() => StartRoomAsync(false), "加入房间失败");
        leave.Click += (_, _) => _ = EndRoomAsync("已离开房间");
        eye.Click += (_, _) => { revealed = !revealed; ShowInvite(); };
        copy.Click += (_, _) =>
        {
            if (currentRoom == null) return;
            try { Clipboard.SetText(currentRoom.Invite); status.Text = "邀请码已复制，请发给一起游玩的好友。"; }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = "剪贴板正忙，可显示邀请码后手动复制。"; }
        };
        gamePort.TextChanged += (_, _) => UpdateAddressAction();
        copyAddress.Click += (_, _) =>
        {
            if (verifiedAddress is not { } address || currentRoom == null || stopping) return;
            if (Room.ShareAddress(address, gamePort.Text) is not { } endpoint)
            {
                status.Text = "请输入 1 至 65535 的游戏端口，或留空只复制 IP。";
                gamePort.Focus();
                gamePort.SelectAll();
                return;
            }
            try { Clipboard.SetText(endpoint); status.Text = $"已复制 {endpoint}"; }
            catch (System.Runtime.InteropServices.ExternalException) { status.Text = $"剪贴板正忙，请手动复制 {endpoint}"; }
        };
        inspect.ToolTip = "立即刷新成员。前台每 4 秒自动刷新，最小化后每 12 秒刷新。";
        joinInvite.PasswordChanged += (_, _) => UpdateInviteHint();
        joinInvite.IsKeyboardFocusWithinChanged += (_, _) => UpdateInviteHint();
        bootstrap.TextChanged += (_, _) => bootstrapHint.Visibility = Visible(bootstrap.Text.Length == 0);
        inspect.Click += (_, _) => _ = RunActionAsync(RefreshPeers, "刷新失败");
        togglePage.Click += (_, _) => _ = RunActionAsync(TogglePageAsync, "切换页面失败");
        minimize.Click += (_, _) => SystemCommands.MinimizeWindow(this);
        maximize.Click += (_, _) =>
        {
            if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
            else SystemCommands.MaximizeWindow(this);
        };
        closeWindow.Click += (_, _) => Close();
        StateChanged += (_, _) =>
        {
            maximizeGlyph.Kind = WindowState == WindowState.Maximized ? "restore" : "maximize";
            frame.Margin = WindowState == WindowState.Maximized ? SystemParameters.WindowResizeBorderThickness : new Thickness(0);
            bool wasMinimized = timer.Interval == MinimizedInterval;
            timer.Interval = WindowState == WindowState.Minimized ? MinimizedInterval : ForegroundInterval;
            if (wasMinimized && WindowState != WindowState.Minimized && timer.IsEnabled)
            {
                nextDiagnostics = 0;
                _ = RunActionAsync(RefreshRoom, "刷新失败");
            }
        };
        export.Click += (_, _) => ExportLog();
        timer.Tick += (_, _) => _ = RunActionAsync(RefreshRoom, "刷新失败");
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            generation++;
            timer.Stop();
            CloseChatConnection();
            log.Write("关闭大厅");
        };
        SetRoom(null);
        ResetMembers();
        status.Text = "未加入房间";
    }

    private static Visibility Visible(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (CancelUpdateForClose())
        {
            e.Cancel = true;
            return;
        }
        if (!starting && !stopping && !tunnel.HasCore) return;
        e.Cancel = true;
        closeAfterRoom = true;
        status.Text = "正在结束联机并关闭大厅…";
        if (starting) startCancellation!.Cancel();
        else if (!stopping) _ = EndRoomAsync("已离开房间");
    }

    internal ContextMenu OpenGames()
    {
        var menu = new ContextMenu
        {
            Style = (Style)FindResource("GameMenu"),
            PlacementTarget = games,
            Placement = PlacementMode.Bottom,
            Width = games.ActualWidth,
            FontFamily = games.FontFamily
        };
        foreach (var game in GameProfile.All)
        {
            var item = new MenuItem { Header = game.Name, IsChecked = selectedGame == game };
            if (item.IsChecked) AutomationProperties.SetItemStatus(item, "当前游戏模块");
            item.Click += (_, _) => { selectedGame = game; gameName.Text = game.Name; };
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
        return menu;
    }

    internal void SwitchPage(bool diagnostic)
    {
        mainPage.Visibility = Visible(!diagnostic);
        diagnosticsPage.Visibility = Visible(diagnostic);
        pageIcon.Kind = diagnostic ? "back" : "pulse";
        pageLabel.Text = diagnostic ? "返回大厅" : "网络诊断";
        AutomationProperties.SetName(togglePage, pageLabel.Text);
        RefreshChatVisibility();
    }

    internal void SetRoom(Room? room, bool hosting = false)
    {
        if (room != null && currentRoom == null) customBootstrap = bootstrap.Text;
        if (room != null) bootstrap.Text = room.Bootstrap;
        else if (currentRoom != null) bootstrap.Text = customBootstrap;
        currentRoom = room;
        bool active = room != null;
        verifiedAddress = null;
        gamePort.Clear();
        portBox.Visibility = Visible(hosting && room?.Game.Id is "MCLAN" or "CUSTOM");
        copyAddress.Visibility = Visible(active);
        UpdateAddressAction();
        CloseChatConnection();
        ResetChatUi(active);
        bootstrap.IsEnabled = games.IsEnabled = !active;
        host.Visibility = join.Visibility = Visible(!active);
        leave.Visibility = copy.Visibility = eye.Visibility = inspect.Visibility = guideBar.Visibility = Visible(active);
        inspect.IsEnabled = active && !inspecting;
        invite.Visibility = Visible(active);
        joinInvite.Visibility = Visible(!active);
        if (active) joinInvite.Clear();
        revealed = false;
        ShowInvite();
        if (room != null)
        {
            guideTitle.Text = hosting ? "房主开房步骤" : "加入游戏步骤";
            string instructions = hosting ? room.Game.HostGuide : room.Game.GuestGuide;
            guide.Text = (hosting ? room.Game.HostSteps : room.Game.GuestSteps) ?? instructions;
            guide.ToolTip = instructions;
        }
        emptyTitle.Text = active ? "正在查询房间成员" : "等待加入房间";
        statusIcon.Kind = active ? "refresh" : "people";
        SetConnection(active ? "正在组网" : "未加入房间");
    }

    private void UpdateAddressAction()
    {
        bool hasPort = !string.IsNullOrWhiteSpace(gamePort.Text);
        gamePortHint.Visibility = Visible(!hasPort);
        copyAddress.Content = hasPort ? "复制地址" : "复制本机 IP";
        copyAddress.IsEnabled = verifiedAddress != null && !stopping;
        copyAddress.ToolTip = verifiedAddress == null ? "正在等待本机虚拟 IP"
            : Room.ShareAddress(verifiedAddress, gamePort.Text) ?? "请输入 1 至 65535 的端口";
    }

    private void UpdateInviteHint()
    {
        using var password = joinInvite.SecurePassword;
        inviteHint.Visibility = Visible(currentRoom == null && !joinInvite.IsKeyboardFocusWithin && password.Length == 0);
    }

    private void ShowInvite()
    {
        invite.Text = currentRoom == null ? "" : revealed ? currentRoom.Invite : "•••• •••• ••••";
        UpdateInviteHint();
        string label = revealed ? "隐藏邀请码" : "显示邀请码";
        eye.ToolTip = label;
        AutomationProperties.SetName(eye, label);
    }

    private void SetConnection(string label, bool ready = false, string? details = null)
    {
        roomState.Text = "●  " + label;
        roomState.ToolTip = details ?? label;
        roomState.SetResourceReference(TextBlock.ForegroundProperty, ready ? "Green" : "Muted");
    }

    private void ResetMembers()
    {
        ShowPeers(null, "尚未加入房间");
        ShowDiagnostics("尚未加入房间", "尚未加入房间", null);
        memberStatus.Text = "创建房间邀请好友，或使用好友的邀请码加入。";
        countBadge.Text = "0 人";
        localAddress.Text = "";
    }

    internal void ShowPeers(NetworkReport.PeerState? snapshot, string report)
    {
        var rows = snapshot?.Nodes ?? [];
        var players = snapshot?.Players ?? [];
        members.ShowNodes(players);
        diagnosticNodes.ShowNodes(rows);
        members.Visibility = Visible(players.Length != 0);
        emptyState.Visibility = Visible(players.Length == 0);
        diagnosticNodes.Visibility = Visible(rows.Length != 0);
        peerNotice.Visibility = Visible(rows.Length == 0);
        peerNotice.Text = rows.Length == 0 ? report : "";
        memberStatus.Text = snapshot?.Summary ?? "暂时无法读取成员，请查看网络诊断。";
        countBadge.Text = snapshot == null ? "待查询" : $"{players.Length} 人";
        verifiedAddress = snapshot?.AssignedAddress;
        UpdateAddressAction();
        SetConnection(currentRoom == null ? "未加入房间" : snapshot?.RoomLabel ?? "成员查询失败，重试中",
            snapshot?.HasTeammates == true, snapshot?.Summary);
    }

    internal void ShowDiagnostics(string connectors, string broadcast, NetworkReport.BroadcastCounts? counts)
    {
        connectorSummary.Text = connectors;
        connectorSummary.ToolTip = connectors;
        broadcastSummary.Text = broadcast;
        broadcastSummary.ToolTip = broadcast;
        broadcastSummary.Visibility = Visible(counts == null);
        broadcastGrid.Visibility = Visible(counts != null);
        if (counts != null)
            (captured.Text, forwarded.Text, failed.Text) = (counts.Captured, counts.Forwarded, counts.Failed);
    }

    private async Task StartRoomAsync(bool hosting)
    {
        if (starting || stopping || tunnel.HasCore || applyingUpdate || closeAfterRoom) return;
        Room room;
        try { room = hosting ? Room.Create(selectedGame, bootstrap.Text) : Room.ParseInvite(joinInvite.Password, bootstrap.Text); }
        catch (FormatException error) { ReportFailure(hosting ? "创建失败" : "加入失败", error); return; }
        if (room.Game != selectedGame)
        {
            if (MessageBox.Show(this, $"这是「{room.Game.Name}」的邀请码。切换游戏并加入房间？",
                "切换游戏模块", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            selectedGame = room.Game;
            gameName.Text = selectedGame.Name;
        }
        using var cancellation = new CancellationTokenSource();
        startCancellation = cancellation;
        host.IsEnabled = join.IsEnabled = bootstrap.IsEnabled = games.IsEnabled = joinInvite.IsEnabled = false;
        try
        {
            var game = room.Game;
            log.Write($"{(hosting ? "创建" : "加入")} {game.Id} 房间标识 {room.Network}；UDP 广播中继 {(game.RelayBroadcast ? "请求开启" : "关闭")}");
            status.Text = "正在准备联机引擎…";
            await Task.Run(() => tunnel.StartAsync(room, hosting, cancellation.Token));
            if (closeAfterRoom) return;
            lastPeerReport = "";
            nextDiagnostics = 0;
            generation++;
            SetRoom(room, hosting);
            ShowDiagnostics("正在查询…", "正在查询…", null);
            status.Text = hosting ? "房间已创建，可复制邀请码发给好友。" : "已使用邀请码，请保持大厅运行。";
            memberStatus.Text = "正在查找房间成员…";
            timer.Start();
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception error)
        {
            SetRoom(null);
            ReportFailure("启动失败", error);
        }
        finally
        {
            startCancellation = null;
            host.IsEnabled = join.IsEnabled = joinInvite.IsEnabled = true;
            if (closeAfterRoom) Close();
            else if (!timer.IsEnabled && tunnel.HasCore) await EndRoomAsync(status.Text);
        }
        if (closeAfterRoom || !timer.IsEnabled) return;
        _ = RunActionAsync(WatchCoreExitAsync, "读取内核退出状态失败");
        await RunActionAsync(RefreshRoom, "刷新失败");
    }

    private async Task WatchCoreExitAsync()
    {
        int current = generation;
        int code = await tunnel.Exited;
        if (current == generation)
            await EndRoomAsync($"EasyTier 已退出（{code}）。请检查内核文件和虚拟网卡后重试。");
    }

    private async Task TogglePageAsync()
    {
        SwitchPage(!diagnosticsOpen);
        if (diagnosticsOpen && timer.IsEnabled) await RefreshDiagnostics();
    }

    private async Task RunActionAsync(Func<Task> action, string failure)
    {
        int current = generation;
        try { await action(); }
        catch (Exception error)
        {
            if (current == generation) ReportFailure(failure, error);
        }
    }

    private void ReportFailure(string context, Exception error)
    {
        string message = $"{context}：{SessionLog.Redact(error.Message)}";
        status.Text = message;
        log.Write(message);
    }

    private Task RefreshRoom()
    {
        if (!timer.IsEnabled) return Task.CompletedTask;
        var peersTask = RefreshPeers();
        return diagnosticsOpen && WindowState != WindowState.Minimized && Environment.TickCount64 >= nextDiagnostics
            ? Task.WhenAll(peersTask, RefreshDiagnostics())
            : peersTask;
    }

    private async Task<string> Fetch(string command, Func<string, string> render)
    {
        try { return await tunnel.Query(command, render); }
        catch (Exception error) { return $"查询失败（{command}） {SessionLog.Redact(error.Message)}"; }
    }

    private async Task RefreshPeers()
    {
        if (inspecting || !timer.IsEnabled) return;
        int current = generation;
        inspecting = true;
        inspect.IsEnabled = false;
        try
        {
            var expected = tunnel.HostAddress;
            var before = tunnel.InitialBindings;
            NetworkReport.PeerState? snapshot = null;
            string report = await Fetch("peer", json =>
            {
                snapshot = NetworkReport.ReadPeers(json).CheckLocalAddress(expected,
                    address => HostNetwork.Check(address, before, HostNetwork.Capture()));
                return snapshot.Details;
            });
            if (current != generation) return;
            ApplyPeerReport(snapshot, report);
            if (report != lastPeerReport)
            {
                log.Write(report);
                lastPeerReport = report;
            }
        }
        finally
        {
            if (current == generation)
            {
                inspecting = false;
                inspect.IsEnabled = timer.IsEnabled;
                if (refreshAfterInspection)
                {
                    refreshAfterInspection = false;
                    _ = RunActionAsync(RefreshPeers, "刷新房间成员失败");
                }
            }
        }
    }

    internal void ApplyPeerReport(NetworkReport.PeerState? snapshot, string report)
    {
        ShowPeers(snapshot, report);
        if (snapshot == null)
        {
            localAddress.Text = "";
            SuspendChatForStaleRoster();
            return;
        }
        if (localAddress.Text != snapshot.LocalStatus)
        {
            localAddress.Text = snapshot.LocalStatus;
            log.Write(snapshot.LocalStatus);
        }
        RefreshChatConnection(snapshot);
    }

    private async Task RefreshDiagnostics()
    {
        if (readingDiagnostics) return;
        readingDiagnostics = true;
        int current = generation;
        nextDiagnostics = Environment.TickCount64 + 12_000;
        try
        {
            NetworkReport.BroadcastCounts? counts = null;
            var reports = await Task.WhenAll(Fetch("connector", NetworkReport.Connectors), Fetch("stats", json =>
            {
                counts = NetworkReport.ReadBroadcast(json);
                return counts?.ToString() ?? "内核尚未报告广播计数。";
            }));
            if (current != generation) return;
            if (connectorSummary.Text != reports[0] || broadcastSummary.Text != reports[1])
                log.Write($"引导节点  {reports[0]}  广播中继  {reports[1]}");
            ShowDiagnostics(reports[0], reports[1], counts);
        }
        finally
        {
            if (current == generation) readingDiagnostics = false;
        }
    }


    private void ExportLog()
    {
        var dialog = new SaveFileDialog { Filter = "诊断日志 (*.txt)|*.txt", FileName = $"GameLobby-{DateTime.Now:yyyyMMdd-HHmmss}.txt" };
        if (dialog.ShowDialog(this) != true) return;
        try
        {
            File.WriteAllText(dialog.FileName, log.Snapshot(), System.Text.Encoding.UTF8);
            status.Text = "已导出最近的诊断记录。";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { status.Text = e.Message; }
    }

    private async Task EndRoomAsync(string message)
    {
        if (stopping) return;
        stopping = true;
        generation++;
        timer.Stop();
        inspecting = refreshAfterInspection = readingDiagnostics = false;
        inspect.IsEnabled = leave.IsEnabled = false;
        verifiedAddress = null;
        UpdateAddressAction();
        CloseChatConnection();
        SetChatStatus("正在离开房间…", false);
        status.Text = "正在停止联机内核…";
        try { await tunnel.StopAsync(); }
        catch (Exception error)
        {
            closeAfterRoom = false;
            // Startup can fail before SetRoom has made the leave button available.
            host.IsEnabled = join.IsEnabled = false;
            leave.Visibility = Visibility.Visible;
            SetConnection("停止失败，请重试");
            SetChatStatus("请重试离开房间", false);
            ReportFailure("无法停止联机内核，请重试", error);
            return;
        }
        finally
        {
            stopping = false;
            leave.IsEnabled = true;
        }
        log.Write(message);
        SetRoom(null);
        host.IsEnabled = join.IsEnabled = true;
        ResetMembers();
        status.Text = message;
        // StopAsync may have completed synchronously inside the Closing event.
        if (closeAfterRoom) _ = Dispatcher.InvokeAsync(Close);
    }
}
