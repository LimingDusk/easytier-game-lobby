using System.Net;
using System.Net.Sockets;

namespace GameLobby;

public partial class Lobby
{
    private sealed record ChatSubmission(ChatMessage Message, int Recipients, Task<int> Delivery);

    private RoomChat? roomChat;
    private ChatInbox? chatInbox;
    private IPAddress? chatAddress;
    private string chatName = "";
    private int chatPeerCount;
    private bool waitingForPeers;

    private void RefreshChatConnection(NetworkReport.PeerState snapshot)
    {
        if (currentRoom is not { } room) return;
        var local = snapshot.Nodes.FirstOrDefault(member => member.Local);
        if (local == null || snapshot.AssignedAddress is not { } assignedAddress)
        {
            DisconnectChatTransport();
            SetChatStatus("正在等待本机虚拟 IP…", false);
            return;
        }

        if (!assignedAddress.Equals(chatAddress))
        {
            DisconnectChatTransport();
            int current = generation;
            string name = string.IsNullOrWhiteSpace(local.Name) ? "本机" : local.Name;
            chatInbox ??= new ChatInbox(action => _ = Dispatcher.InvokeAsync(action),
                message => ShowChatMessage(message, false));
            RoomChat? connection = null;
            try
            {
                connection = new RoomChat(assignedAddress, room.Secret, chatInbox.TryAccept,
                    refreshPeers: () =>
                    {
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (current != generation || connection == null || !ReferenceEquals(roomChat, connection)) return;
                            if (inspecting) refreshAfterInspection = true;
                            else _ = RunActionAsync(RefreshPeers, "刷新房间成员失败");
                        });
                    });
            }
            catch (SocketException)
            {
                SetChatStatus("暂时无法启用房间聊天，正在重试…", false);
                return;
            }
            roomChat = connection;
            chatAddress = assignedAddress;
            chatName = name;
            chatPeerCount = -1;
        }

        var targets = snapshot.ChatTargets;
        roomChat!.UpdatePeers(targets);
        bool waiting = targets.Count == 0 && snapshot.WaitingCount > 0;
        if (chatPeerCount == targets.Count && waitingForPeers == waiting) return;
        chatPeerCount = targets.Count;
        waitingForPeers = waiting;
        SetChatStatus(waiting ? "正在等待好友获取虚拟 IP…" :
            chatPeerCount > 0 ? $"可向 {chatPeerCount} 位队友发送消息" : "房间里只有你", !waiting);
    }

    private void SuspendChatForStaleRoster()
    {
        DisconnectChatTransport();
        SetChatStatus("正在重新获取房间成员…", false);
    }

    private ChatSubmission? SubmitChat(string text, Action<int, int> reportProgress)
    {
        if (currentRoom == null || waitingForPeers) return null;
        var connection = roomChat;
        int recipients = chatPeerCount;
        var message = new ChatMessage(chatName.Length == 0 ? "本机" : chatName, text, DateTimeOffset.Now);
        if (connection == null || recipients == 0) return new(message, 0, Task.FromResult(0));
        var progress = recipients > 1 ? new Progress<int>(count => reportProgress(count, recipients)) : null;
        return new(message, recipients, connection.SendAsync(text, progress));
    }

    private void CloseChatConnection()
    {
        chatInbox?.Close();
        chatInbox = null;
        DisconnectChatTransport();
    }

    private void DisconnectChatTransport()
    {
        var previous = roomChat;
        roomChat = null;
        chatAddress = null;
        chatName = "";
        chatPeerCount = 0;
        waitingForPeers = false;
        if (previous != null) _ = DisposeChatConnectionAsync(previous);
    }

    private async Task DisposeChatConnectionAsync(RoomChat connection)
    {
        try { await connection.DisposeAsync(); }
        catch (Exception error) { log.Write($"房间聊天关闭时出错（{error.GetType().Name}）"); }
    }
}
