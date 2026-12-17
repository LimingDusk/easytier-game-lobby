using System.Net;
using System.Net.Sockets;

namespace GameLobby;

public partial class Lobby
{
    private sealed record ChatSubmission(ChatMessage Message, int Recipients, Task<int> Delivery);

    private RoomChat? roomChat;
    private IPAddress? chatAddress;
    private string chatName = "";
    private int chatPeerCount;

    private void RefreshChatConnection(NetworkReport.PeerState snapshot)
    {
        if (currentRoom is not { } room) return;
        var local = snapshot.Nodes.FirstOrDefault(member => member.Local);
        if (local == null || snapshot.AssignedAddress is not { } assignedAddress)
        {
            CloseChatConnection();
            SetChatStatus("正在等待本机虚拟 IP…", false);
            return;
        }

        var peers = new Dictionary<IPAddress, string>();
        foreach (var member in snapshot.Nodes)
        {
            if (member.Local || member.Shared || NetworkReport.ParseAddress(member.Ip) is not { } peer ||
                peer.Equals(assignedAddress))
                continue;
            peers.TryAdd(peer, string.IsNullOrWhiteSpace(member.Name) ? peer.ToString() : member.Name);
        }

        if (!assignedAddress.Equals(chatAddress))
        {
            CloseChatConnection();
            int current = generation;
            string name = string.IsNullOrWhiteSpace(local.Name) ? "本机" : local.Name;
            RoomChat? connection = null;
            try
            {
                connection = new RoomChat(assignedAddress, room.Secret,
                    message =>
                    {
                        _ = Dispatcher.InvokeAsync(() =>
                        {
                            if (current == generation && connection != null && ReferenceEquals(roomChat, connection))
                                ShowChatMessage(message, false);
                        });
                    },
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

        roomChat!.UpdatePeers(peers);
        if (chatPeerCount == peers.Count) return;
        chatPeerCount = peers.Count;
        SetChatStatus(chatPeerCount > 0 ? "可向房间成员发送消息" : "房间里只有你", true);
    }

    private void SuspendChatForStaleRoster()
    {
        CloseChatConnection();
        SetChatStatus("正在重新获取房间成员…", false);
    }

    private ChatSubmission? SubmitChat(string text, Action<int, int> reportProgress)
    {
        if (currentRoom == null) return null;
        var connection = roomChat;
        int recipients = chatPeerCount;
        var message = new ChatMessage(chatName.Length == 0 ? "本机" : chatName, text, DateTimeOffset.Now);
        if (connection == null || recipients == 0) return new(message, 0, Task.FromResult(0));
        var progress = recipients > 1 ? new Progress<int>(count => reportProgress(count, recipients)) : null;
        return new(message, recipients, connection.SendAsync(text, progress));
    }

    private void CloseChatConnection()
    {
        var previous = roomChat;
        roomChat = null;
        chatAddress = null;
        chatName = "";
        chatPeerCount = 0;
        if (previous != null) _ = DisposeChatConnectionAsync(previous);
    }

    private async Task DisposeChatConnectionAsync(RoomChat connection)
    {
        try { await connection.DisposeAsync(); }
        catch (Exception error) { log.Write($"房间聊天关闭时出错（{error.GetType().Name}）"); }
    }
}
