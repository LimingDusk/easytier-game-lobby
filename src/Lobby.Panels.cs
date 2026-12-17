using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using GameLobby.Games;

namespace GameLobby;

public partial class Lobby
{
    private bool isHost;
    private string? coverKey;
    private IInputElement? returnFocus;
    private bool SharingEndpoint => isHost && selectedGame.UsesAddress(directMethod.IsChecked == true);

    private void InitializePanels()
    {
        cover.SizeChanged += (_, _) => UpdateCover();
        backButton.Click += (_, _) => ShowPage(mainPage);
        foreach (var button in new[] { togglePage, roomNetwork, menuNetwork })
            button.Click += (_, _) => _ = RunActionAsync(OpenDiagnosticsAsync, "切换页面失败");
        menuUpdates.Click += (_, _) => SwitchUpdates(true);
        more.Click += (_, _) =>
        {
            menuInvite.Visibility = Visible(currentRoom != null && !stopping);
            menuNetwork.Visibility = Visible(!diagnosticsOpen);
            menuUpdates.Visibility = Visible(updatesPage.Visibility != Visibility.Visible);
            menuLeave.Visibility = leave.Visibility;
            ShowSheet(optionsPanel, "更多选项");
        };
        dismiss.Click += (_, _) => CloseSheet();
        shade.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource == shade) { CloseSheet(); e.Handled = true; }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || applyingUpdate) return;
            if (shade.IsVisible) CloseSheet();
            else if (!mainPage.IsVisible) ShowPage(mainPage);
            else return;
            e.Handled = true;
        };
        joinInvite.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || !join.IsEnabled || e.IsRepeat) return;
            e.Handled = true;
            _ = RunActionAsync(() => StartRoomAsync(false), "加入房间失败");
        };
        foreach (var button in new[] { leave, menuLeave })
            button.Click += (_, _) => ShowSheet(exitPanel, "离开房间？");
        confirmLeave.Click += (_, _) => _ = EndRoomAsync("已离开房间");
        cancelLeave.Click += (_, _) => CloseSheet();
        members.MemberRequested += OpenMember;
        diagnosticNodes.MemberRequested += OpenMember;
        inviteFriends.Click += (_, _) => ShowSheet(invitePanel, "邀请好友");
        menuInvite.Click += (_, _) => ShowSheet(invitePanel, "房间邀请码");
        eye.Click += (_, _) => { revealed = !revealed; ShowInvite(); };
        copy.Click += (_, _) =>
        {
            if (currentRoom != null) CopyValue(currentRoom.Invite, "邀请码已复制，请私发给好友。");
        };
        gameAction.Click += (_, _) => OpenGuide();
        quickGuide.Click += (_, _) => OpenGuide();
        directMethod.Checked += (_, _) => UpdateGuide();
        lanMethod.Checked += (_, _) => UpdateGuide();
        chatPlus.Click += (_, _) => ShowSheet(plusPanel, "发送到房间");
        sendLocal.Click += (_, _) => SendQuickMessage(verifiedAddress?.ToString());
        copyLocal.Click += (_, _) =>
        {
            if (verifiedAddress != null && !stopping) CopyValue(verifiedAddress.ToString(), "本机 IP 已复制。");
        };
        viewChat.Click += (_, _) => { CloseSheet(); ShowChat(true); };
        sendGame.Click += (_, _) => SendQuickMessage(SharingEndpoint ? GameEndpoint() : selectedGame.JoinMessage);
        copyAddress.Click += (_, _) =>
        {
            if (SharingEndpoint && GameEndpoint() is { } endpoint) CopyValue(endpoint, $"已复制 {endpoint}");
        };
        refreshNetwork.Click += (_, _) => _ = RunActionAsync(
            () => Task.WhenAll(RefreshPeers(), RefreshDiagnostics()), "刷新诊断失败");
        nodeButton.Click += (_, _) => ShowSheet(nodePanel, "引导节点");
        bootstrap.IsKeyboardFocusWithinChanged += (_, _) => UpdateNodeLabel();
        nodeDone.Click += (_, _) => CloseSheet();
        advice.Click += (_, _) => ShowSheet(advicePanel, "处理 IP 冲突");
        foreach (var button in new[] { logButton, adviceLog })
            button.Click += (_, _) =>
            {
                logText.Text = log.Snapshot();
                ShowSheet(logPanel, "诊断日志");
                logText.ScrollToEnd();
            };
    }

    private void SelectGame(GameProfile profile)
    {
        selectedGame = profile;
        gameName.Text = selectedGame.Name;
        guideBar.Text = selectedGame.Subtitle;
        UpdateCover();
    }

    private void UpdateCover()
    {
        var wide = cover.ActualWidth >= 3.75 * cover.ActualHeight;
        string key = $"{selectedGame.Cover}-{(dark ? "Dark" : "Light")}{(wide ? "-Wide" : "")}";
        if (key == coverKey || cover.ActualWidth <= 0 || cover.ActualHeight <= 0) return;
        var uri = new Uri($"pack://application:,,,/GameLobby;component/Assets/Covers/{key}.png");
        cover.Background = new ImageBrush(new BitmapImage(uri)) { Stretch = Stretch.Fill };
        coverKey = key;
    }

    internal void SwitchUpdates(bool open) => ShowPage(open ? updatesPage : mainPage);

    private void ShowPage(FrameworkElement page)
    {
        if (applyingUpdate && page != updatesPage) return;
        CloseSheet();
        mainPage.Visibility = logo.Visibility = Visible(page == mainPage);
        diagnosticsPage.Visibility = Visible(page == diagnosticsPage);
        updatesPage.Visibility = Visible(page == updatesPage);
        pageTitle.Text = page == mainPage ? "联机大厅" : diagnosticsOpen ? "网络诊断" : "软件更新";
        backButton.Visibility = Visible(page != mainPage);
        togglePage.Visibility = Visible(page == mainPage && currentRoom == null);
        updateButton.Visibility = Visible(page != updatesPage);
        if (page == mainPage) UpdateCover();
        RefreshChatVisibility();
    }

    private void ShowSheet(FrameworkElement panel, string title)
    {
        if (applyingUpdate) return;
        if (!shade.IsVisible) returnFocus = Keyboard.FocusedElement;
        foreach (UIElement element in panels.Children) element.Visibility = Visible(element == panel);
        sheetTitle.Text = title;
        shade.Visibility = Visibility.Visible;
        ClearFeedback();
        sheetScroll.ScrollToTop();
        dismiss.Focus();
        shell.IsHitTestVisible = false;
        KeyboardNavigation.SetTabNavigation(shell, KeyboardNavigationMode.None);
    }

    private void CloseSheet()
    {
        if (shade.Visibility != Visibility.Visible) return;
        shade.Visibility = Visibility.Collapsed;
        shell.IsHitTestVisible = true;
        KeyboardNavigation.SetTabNavigation(shell, KeyboardNavigationMode.Continue);
        revealed = false;
        ShowInvite();
        logText.Clear();
        returnFocus?.Focus();
        returnFocus = null;
        MarkChatReadIfVisible();
    }

    private void ClearFeedback() => feedback.Visibility = Visibility.Collapsed;

    private void CopyValue(string value, string success)
    {
        try { Clipboard.SetText(value); feedback.Text = success; }
        catch (ExternalException) { feedback.Text = "剪贴板正忙，请稍后重试。"; }
        feedback.Visibility = Visibility.Visible;
    }

    private void OpenMember(NetworkReport.Member member)
    {
        peerDetails.ShowMember(member);
        ShowSheet(peerDetails, "成员详情");
    }

    private void OpenGuide()
    {
        if (currentRoom == null) return;
        UpdateGuide();
        ShowSheet(guidePanel, selectedGame.CanSelectMethod ? "联机方式" : $"{selectedGame.Name} · {actionLabel.Text}");
    }

    private void UpdateGuide()
    {
        ClearFeedback();
        methodBar.Visibility = Visible(selectedGame.CanSelectMethod);
        bool endpoint = SharingEndpoint;
        actionLabel.Text = selectedGame.ActionLabel(isHost);
        quickGuide.Content = actionLabel.Text;
        actionIcon.Kind = isHost && selectedGame.Id != "CIV6" ? "share" : "book";
        guideSteps.ItemsSource = selectedGame.Steps(isHost, directMethod.IsChecked == true);
        addressPanel.Visibility = portBox.Visibility = copyAddress.Visibility = Visible(endpoint);
        gamePortHint.Text = selectedGame.RequiresPort ? "必填" : "可选";
        addressHint.Text = selectedGame.RequiresPort
            ? "单人世界按 Esc → 对局域网开放，填写游戏聊天栏显示的端口。重新开放世界后请核对新端口。"
            : "先在游戏中建房。若只需 IP 直连，端口可留空。";
        viewChat.Visibility = Visible(!isHost);
        sendGame.Visibility = Visible(isHost);
        sendGame.Content = endpoint ? "发送到房间聊天" : "把加入步骤发到聊天";
        UpdateAddressAction();
    }

    private string? GameEndpoint() => !stopping && currentRoom != null && SharingEndpoint
        ? selectedGame.Endpoint(verifiedAddress, gamePort.Text) : null;

    private void UpdateAddressAction()
    {
        bool hasPort = !string.IsNullOrWhiteSpace(gamePort.Text);
        string? endpoint = GameEndpoint();
        gamePortHint.Visibility = Visible(!hasPort);
        addressText.Text = verifiedAddress?.ToString() ?? "等待确认";
        endpointLabel.Text = endpoint ?? (verifiedAddress == null ? "正在等待本机虚拟 IP"
            : !hasPort ? "请输入本次开放的游戏端口" : "端口应为 1 至 65535 的整数");
        endpointLabel.SetResourceReference(TextBlock.ForegroundProperty, endpoint != null ? "Ink"
            : verifiedAddress != null && hasPort ? "Danger" : "Muted");
        copyAddress.Content = hasPort || selectedGame.RequiresPort ? "复制游戏地址" : "复制本机 IP";
        copyAddress.IsEnabled = endpoint != null;
        copyAddress.ToolTip = endpointLabel.Text;
        copyLocal.IsEnabled = verifiedAddress != null && !stopping;
        copyLocal.ToolTip = addressText.Text;
        sendLocal.IsEnabled = chatCanSend && copyLocal.IsEnabled;
        sendGame.IsEnabled = chatCanSend && !stopping && isHost && (!SharingEndpoint || endpoint != null);
        sendLocal.ToolTip = sendLocal.IsEnabled ? verifiedAddress?.ToString() : chatStatus.Text;
        sendGame.ToolTip = !chatCanSend ? chatStatus.Text : SharingEndpoint ? endpointLabel.Text : selectedGame.JoinMessage;
    }

    private void SendQuickMessage(string? message)
    {
        if (message == null || !chatCanSend || stopping || currentRoom == null) return;
        CloseSheet();
        ShowChat(true);
        _ = RunActionAsync(() => SubmitChatAsync(message), "发送聊天消息失败");
    }

    private void UpdateNodeLabel()
    {
        bool auto = string.IsNullOrWhiteSpace(bootstrap.Text);
        bootstrapHint.Visibility = Visible(auto && !bootstrap.IsKeyboardFocused);
        nodeLabel.Text = currentRoom != null ? "当前房间" : auto ? "随机选择" : "手动指定";
        nodeHint.Text = currentRoom != null ? "当前房间的引导地址。离开后可更改建房设置。"
            : "仅在建房时使用。输入 tcp://主机:端口 或 udp://主机:端口，留空时随机选择共享节点。";
    }

    private void ShowNetworkSummary(NetworkReport.PeerState? state)
    {
        bool conflict = state?.HasAddressConflict == true;
        diagnosisTitle.Text = currentRoom == null ? "未加入房间" : conflict ? "虚拟 IP 冲突" :
            state?.HasTeammates == true ? "已发现队友" : state?.RoomLabel ?? "正在查询成员";
        diagnosisTitle.SetResourceReference(TextBlock.ForegroundProperty, conflict ? "Danger" : "Ink");
        advice.Visibility = Visible(conflict);
        if (state?.HasTeammates == true)
        {
            var routes = state.Players.Where(p => !p.Local && PeerRow.From(state, p).CopyAddress != null)
                .GroupBy(p => p.Route).Select(g => $"{g.Count()} 人{(g.Key is "直连" or "中转" ? g.Key : "连接方式未知")}");
            diagnosisSummary.Text = string.Join(" · ", routes);
        }
        else diagnosisSummary.Text = currentRoom == null ? "加入房间后可查看节点连接。" :
            state?.Summary ?? "暂时无法读取成员，将自动重试。";
    }
}
