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
        InitializePanels();
        games.Click += (_, _) => OpenGames();
        host.Click += (_, _) => _ = RunActionAsync(() => StartRoomAsync(true), "创建房间失败");
        join.Click += (_, _) => _ = RunActionAsync(() => StartRoomAsync(false), "加入房间失败");
        gamePort.TextChanged += (_, _) => { ClearFeedback(); UpdateAddressAction(); };
        inspect.ToolTip = "立即刷新成员。前台每 4 秒自动刷新，最小化后每 12 秒刷新。";
        joinInvite.PasswordChanged += (_, _) => UpdateInviteHint();
        joinInvite.IsKeyboardFocusWithinChanged += (_, _) => UpdateInviteHint();
        bootstrap.TextChanged += (_, _) => UpdateNodeLabel();
        inspect.Click += (_, _) => _ = RunActionAsync(RefreshPeers, "刷新失败");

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
        export.Click += (_, _) => { CloseSheet(); ExportLog(); };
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
            item.Click += (_, _) => SelectGame(game);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
        return menu;
    }

    internal void SetRoom(Room? room, bool hosting = false)
    {
        CloseSheet();
        if (room != null && currentRoom == null) customBootstrap = bootstrap.Text;
        if (room != null) bootstrap.Text = room.Bootstrap;
        else if (currentRoom != null) bootstrap.Text = customBootstrap;
        currentRoom = room;
        isHost = room != null && hosting;
        bool active = room != null;
        verifiedAddress = null;
        SelectGame(room?.Game ?? selectedGame);
        gamePort.Clear();
        directMethod.IsChecked = true;
        CloseChatConnection();
        ResetChatUi(active);
        bootstrap.IsEnabled = games.IsEnabled = !active;
        home.Visibility = host.Visibility = games.Visibility = Visible(!active);
        leave.Visibility = gameAction.Visibility = inspect.Visibility = Visible(active);
        inviteFriends.Visibility = Visible(isHost);
        inspect.IsEnabled = refreshNetwork.IsEnabled = active && !inspecting;
        togglePage.Visibility = Visible(!active && mainPage.Visibility == Visibility.Visible);
        if (active) joinInvite.Clear();
        revealed = false;
        ShowInvite();
        UpdateNodeLabel();
        UpdateGuide();
        emptyTitle.Text = "正在查询房间成员";
        statusIcon.Kind = active ? "refresh" : "people";
        SetConnection(active ? "正在组网" : "当前游戏");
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
        roomState.Text = label;
        roomState.ToolTip = details ?? label;
        stateLight.Visibility = Visible(currentRoom != null);
        stateLight.Fill = ready ? System.Windows.Media.Brushes.LightGreen : System.Windows.Media.Brushes.Gold;
    }

    private void ResetMembers()
    {
        ShowPeers(null, "尚未加入房间");
        ShowDiagnostics("尚未加入房间", "尚未加入房间", null);
        countBadge.Text = "0 人";
        localAddress.Text = "";
    }

    internal void ShowPeers(NetworkReport.PeerState? snapshot, string report)
    {
        var rows = snapshot?.Nodes ?? [];
        var players = snapshot?.Players ?? [];
        members.ShowPeers(snapshot);
        diagnosticNodes.ShowPeers(snapshot);
        networkMap.ShowPeers(snapshot);
        peerDetails.ShowPeers(snapshot);
        ShowNetworkSummary(snapshot);
        members.Visibility = Visible(players.Length != 0);
        emptyState.Visibility = Visible(players.Length == 0);
        diagnosticNodes.Visibility = Visible(rows.Length != 0);
        peerNotice.Visibility = Visible(rows.Length == 0);
        peerNotice.Text = rows.Length == 0 ? report : "";
        memberStatus.Text = snapshot?.Summary ?? "暂时无法读取成员，请查看网络诊断。";
        emptyTitle.Text = snapshot == null ? "正在重新查询成员" : "正在等待本机节点";
        rosterNotice.Visibility = Visible(players.Length > 0 && snapshot?.HasTeammates != true);
        rosterNotice.Text = snapshot?.Summary ?? "";
        countBadge.Text = snapshot == null ? "待查询" : $"{players.Length} 人";
        if (!Equals(verifiedAddress, snapshot?.AssignedAddress) && !invitePanel.IsVisible) ClearFeedback();
        verifiedAddress = snapshot?.AssignedAddress;
        UpdateAddressAction();
        SetConnection(currentRoom == null ? "当前游戏" : snapshot?.RoomLabel ?? "成员查询失败，重试中",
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
        CloseSheet();
        Room room;
        try { room = hosting ? Room.Create(selectedGame, bootstrap.Text) : Room.ParseInvite(joinInvite.Password, bootstrap.Text); }
        catch (FormatException error) { ReportFailure(hosting ? "创建失败" : "加入失败", error); return; }
        if (room.Game != selectedGame)
        {
            if (MessageBox.Show(this, $"这是「{room.Game.Name}」的邀请码。切换游戏并加入房间？",
                "切换游戏模块", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;
            SelectGame(room.Game);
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

    private async Task OpenDiagnosticsAsync()
    {
        ShowPage(diagnosticsPage);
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
        inspect.IsEnabled = refreshNetwork.IsEnabled = false;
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
                inspect.IsEnabled = refreshNetwork.IsEnabled = timer.IsEnabled;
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
        CloseSheet();
        inspect.IsEnabled = refreshNetwork.IsEnabled = leave.IsEnabled = gameAction.IsEnabled = inviteFriends.IsEnabled = false;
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
            leave.IsEnabled = gameAction.IsEnabled = inviteFriends.IsEnabled = true;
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
