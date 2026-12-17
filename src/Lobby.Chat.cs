using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;

namespace GameLobby;

public partial class Lobby
{
    private const double ChatWideContentWidth = 820;
    private const double ChatPanelGap = 20;
    private const int ChatHistoryLimit = 120;

    private sealed class ChatLine(string name, string header, string text, bool own, string delivery) : INotifyPropertyChanged
    {
        public string Name { get; } = name;
        public string Header { get; } = header;
        public string Text { get; } = text;
        public bool Own { get; } = own;
        public string Delivery
        {
            get => delivery;
            set
            {
                delivery = value;
                PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Delivery)));
            }
        }

        public event PropertyChangedEventHandler? PropertyChanged;
    }

    private bool chatActive, chatExpanded, chatUnread, chatCanSend;
    private int chatUiGeneration;

    private bool ViewingChat => chatPanel.IsVisible && shade.Visibility != Visibility.Visible && IsActive && WindowState != WindowState.Minimized;
    private bool AtLatestChatMessage => chatScroll.ScrollableHeight - chatScroll.VerticalOffset <= 1;

    private void InitializeChat()
    {
        chatInput.MaxLength = RoomChat.MaxMessageLength;
        chatToggle.Click += (_, _) => ShowChat(!chatExpanded);
        chatClose.Click += (_, _) => ShowChat(false);
        chatSend.Click += (_, _) => _ = RunActionAsync(() => SubmitChatAsync(), "发送聊天消息失败");
        chatInput.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None) return;
            e.Handled = true;
            if (!e.IsRepeat) _ = RunActionAsync(() => SubmitChatAsync(), "发送聊天消息失败");
        };
        chatInput.TextChanged += (_, _) => UpdateChatComposer();
        chatInput.IsKeyboardFocusWithinChanged += (_, _) => UpdateChatComposer();
        chatScroll.ScrollChanged += (_, _) => MarkChatReadIfVisible();
        roomContent.SizeChanged += (_, _) => LayoutChatPanel();
        Activated += (_, _) => MarkChatReadIfVisible();
        StateChanged += (_, _) => MarkChatReadIfVisible();
    }

    private void ShowChat(bool open)
    {
        if (!chatActive) return;
        chatExpanded = open;
        RefreshChatVisibility();
        if (!open) { chatToggle.Focus(); return; }
        chatScroll.ScrollToBottom();
        if (chatCanSend) chatInput.Focus();
    }

    private void ResetChatUi(bool active)
    {
        chatUiGeneration++;
        chatActive = active;
        chatExpanded = active && roomContent.ActualWidth >= ChatWideContentWidth;
        chatMessages.Items.Clear();
        chatScroll.ScrollToTop();
        chatEmpty.Visibility = Visibility.Visible;
        chatInput.Clear();
        SetChatUnread(false);
        SetChatStatus(active ? "正在组网…" : "", false);
        RefreshChatVisibility();
    }

    private void RefreshChatVisibility()
    {
        chatAction.Visibility = Visible(chatActive && mainPage.Visibility == Visibility.Visible);
        LayoutChatPanel();
        chatToggle.SetResourceReference(Control.ForegroundProperty, chatExpanded ? "Accent" : "Ink");
        UpdateChatToggleLabel();
        MarkChatReadIfVisible();
    }

    private void LayoutChatPanel()
    {
        bool wide = chatExpanded && roomContent.ActualWidth >= ChatWideContentWidth;
        chatColumn.Width = new GridLength(wide ? Math.Clamp(roomContent.ActualWidth * .40, 320, 460) + ChatPanelGap : 0);
        Grid.SetColumn(chatPanel, wide ? 1 : 0);
        Grid.SetRow(chatPanel, wide ? 0 : 1);
        Grid.SetRowSpan(chatPanel, wide ? 2 : 1);
        chatPanel.Margin = new Thickness(wide ? ChatPanelGap : 0, wide ? 0 : 10, 0, 0);
        membersCard.Visibility = Visible(chatActive && (!chatExpanded || wide));
        chatPanel.Visibility = Visible(chatExpanded);
    }

    private void MarkChatReadIfVisible()
    {
        if (chatUnread && ViewingChat && AtLatestChatMessage) SetChatUnread(false);
    }

    private void SetChatUnread(bool unread)
    {
        chatUnread = unread;
        chatUnreadDot.Visibility = Visible(unread);
        UpdateChatToggleLabel();
    }

    private void UpdateChatToggleLabel()
    {
        string action = chatExpanded ? "收起房间聊天" : "展开房间聊天";
        string label = chatUnread ? $"{action}，有未读消息" : action;
        chatToggle.ToolTip = label;
        AutomationProperties.SetName(chatToggle, label);
    }

    internal void SetChatStatus(string text, bool canSend)
    {
        chatCanSend = canSend;
        chatStatus.Text = text;
        UpdateChatComposer();
        UpdateAddressAction();
    }

    private void UpdateChatComposer()
    {
        chatInput.IsReadOnly = !chatCanSend;
        chatInputHint.Visibility = Visible(chatInput.Text.Length == 0 && !chatInput.IsKeyboardFocusWithin);
        chatSend.IsEnabled = chatCanSend && !string.IsNullOrWhiteSpace(chatInput.Text);
    }

    internal void ShowChatMessage(ChatMessage message, bool own)
    {
        if (chatActive) AppendChatLine(message, own, "");
    }

    private ChatLine AppendChatLine(ChatMessage message, bool own, string delivery)
    {
        bool follow = ViewingChat && AtLatestChatMessage && !chatMessages.IsKeyboardFocusWithin;
        string name = own ? $"我（{message.Name}）" : message.Name;
        var line = new ChatLine(message.Name, $"{name}　{message.SentAt.ToLocalTime():HH:mm}", message.Text, own, delivery);
        chatMessages.Items.Add(line);
        chatEmpty.Visibility = Visibility.Collapsed;
        if (chatMessages.Items.Count > ChatHistoryLimit)
        {
            double removedHeight = (chatMessages.ItemContainerGenerator.ContainerFromIndex(0) as FrameworkElement)?.ActualHeight ?? 0;
            chatMessages.Items.RemoveAt(0);
            if (!follow && removedHeight > 0) chatScroll.ScrollToVerticalOffset(Math.Max(0, chatScroll.VerticalOffset - removedHeight));
        }
        if (follow) chatScroll.ScrollToBottom();
        else if (!own) SetChatUnread(true);
        return line;
    }

    private async Task SubmitChatAsync(string? quickMessage = null)
    {
        if (!chatCanSend || (quickMessage == null && !chatSend.IsEnabled)) return;
        int current = chatUiGeneration;
        ChatLine? pending = null;
        int confirmed = 0;
        void ShowProgress(int count, int total)
        {
            // Dispatcher callbacks from different peers may arrive out of order or after completion.
            if (pending == null || current != chatUiGeneration || count <= confirmed) return;
            confirmed = count;
            pending.Delivery = $"已送达 {count}/{total}，发送中…";
        }

        if (SubmitChat(quickMessage ?? chatInput.Text.Trim(), ShowProgress) is not { } submission) return;
        var line = AppendChatLine(submission.Message, own: true, submission.Recipients == 0 ? "仅自己可见" : "发送中");
        if (quickMessage == null) chatInput.Clear();
        chatInput.Focus();
        if (submission.Recipients == 0) return;

        pending = line;
        try
        {
            int delivered = await submission.Delivery;
            if (current == chatUiGeneration)
                line.Delivery = delivered > 0 ? $"已送达 {delivered}/{submission.Recipients}" : "未获送达确认";
        }
        catch
        {
            if (current == chatUiGeneration) line.Delivery = "未获送达确认";
            throw;
        }
        finally { pending = null; }
    }

    private void MessageBodyFocused(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is TextBox body && Mouse.LeftButton != MouseButtonState.Pressed)
        {
            body.SelectAll();
            body.BringIntoView();
        }
    }

    private void NavigateMessages(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None || e.Key is not (Key.Up or Key.Down) ||
            sender is not TextBox { DataContext: ChatLine line }) return;
        int target = chatMessages.Items.IndexOf(line) + (e.Key == Key.Up ? -1 : 1);
        if (target >= 0 && target < chatMessages.Items.Count &&
            chatMessages.ItemContainerGenerator.ContainerFromIndex(target) is ContentPresenter item &&
            chatMessages.ItemTemplate.FindName("messageBody", item) is TextBox body)
            e.Handled = body.Focus();
    }

    private async void CopyChatMessage(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ChatLine line, Content: Glyph { Kind: "copy" } icon } button) return;
        bool copied = true;
        try { Clipboard.SetText(line.Text); }
        catch (ExternalException) { copied = false; }

        icon.Kind = copied ? "check" : "close";
        string feedback = copied ? "消息已复制" : "剪贴板正忙，请重试";
        button.ToolTip = feedback;
        button.SetResourceReference(Control.BackgroundProperty, "Tint");
        button.SetResourceReference(Control.ForegroundProperty, copied ? "Green" : "Ink");
        button.SetResourceReference(Control.BorderBrushProperty, copied ? "Green" : "Muted");
        AutomationProperties.SetName(button, feedback);
        UIElementAutomationPeer.CreatePeerForElement(button)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        await Task.Delay(1600);
        icon.Kind = "copy";
        button.ToolTip = "复制消息";
        button.ClearValue(Control.BackgroundProperty);
        button.ClearValue(Control.ForegroundProperty);
        button.ClearValue(Control.BorderBrushProperty);
        AutomationProperties.SetName(button, "复制消息");
    }
}
