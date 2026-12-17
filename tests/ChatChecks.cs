using System.Collections.Concurrent;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using GameLobby;

internal static class ChatChecks
{
    private static Func<ChatMessage, bool> Collect(ConcurrentQueue<ChatMessage> messages) =>
        message => { messages.Enqueue(message); return true; };

    public static async Task RunAsync(string roomSecret, string otherRoomSecret)
    {
        var first = IPAddress.Loopback;
        // macOS only binds 127.0.0.1 by default. A configured local IPv4 can make the same round trip.
        var second = OperatingSystem.IsMacOS() ? LocalNetworkAddress() : IPAddress.Parse("127.0.0.2");
        if (second == null)
        {
            Console.WriteLine("Room chat network checks skipped because a second local IPv4 is unavailable.");
            return;
        }

        var atFirst = new ConcurrentQueue<ChatMessage>();
        var atSecond = new ConcurrentQueue<ChatMessage>();
        var rosterRefresh = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int port = FreePort(first);
        await using (var sender = new RoomChat(first, roomSecret, Collect(atFirst), port))
        await using (var receiver = new RoomChat(second, roomSecret, Collect(atSecond), port,
            refreshPeers: () => rosterRefresh.TrySetResult()))
        {
            Check(await sender.SendAsync("房间还没有其他成员") == 0, "Chat without peers reports no delivery");
            sender.UpdatePeers(new Dictionary<IPAddress, string> { [second] = "Nova" });
            var delivery = sender.SendAsync("  可以进游戏了！  ");
            await rosterRefresh.Task.WaitAsync(TimeSpan.FromSeconds(3));
            Check(atSecond.IsEmpty, "Authenticated chat requests a refresh but waits for the sending address in the receiver's roster");
            receiver.UpdatePeers(new Dictionary<IPAddress, string> { [first] = "Ming-PC" });
            Check(await delivery == 1 && atSecond.TryDequeue(out var firstMessage) &&
                  firstMessage is { Name: "Ming-PC", Text: "可以进游戏了！" }, "Chat delivery uses the receiver's roster name and trims input");

            string longest = new('联', RoomChat.MaxMessageLength);
            Check(await receiver.SendAsync(longest) == 1 && atFirst.TryDequeue(out var response) &&
                  response.Name == "Nova" && response.Text == longest, "Chat sends the longest valid Unicode message in either direction");
            foreach (string invalid in new[] { " \r\n ", longest + "游" })
            {
                bool rejected = false;
                try { await sender.SendAsync(invalid); }
                catch (ArgumentException) { rejected = true; }
                Check(rejected, "Chat rejects blank and oversized messages");
            }
        }

        port = FreePort(first);
        await using (var sender = new RoomChat(first, roomSecret, Collect(atFirst), port))
        await using (var otherRoom = new RoomChat(second, otherRoomSecret, Collect(atSecond), port))
        {
            sender.UpdatePeers(new Dictionary<IPAddress, string> { [second] = "Nova" });
            otherRoom.UpdatePeers(new Dictionary<IPAddress, string> { [first] = "Ming-PC" });
            Check(await sender.SendAsync("这条消息只属于当前房间") == 0 && atSecond.IsEmpty,
                "A peer with another room secret receives no chat or delivery acknowledgment");
        }
        await CheckInboxAsync(first, second, roomSecret);
        await CheckDelayedRosterAsync(first, second, roomSecret);
        await CheckOrderedDeliveryAsync(first, second, roomSecret);
        await CheckQueuedTimeoutAsync(second, first, roomSecret);
        if (!OperatingSystem.IsMacOS())
            await CheckSlowPeerIsolationAsync(first, second, IPAddress.Parse("127.0.0.3"), roomSecret);
        else Console.WriteLine("The three-address slow-peer scenario is skipped on macOS without extra loopback aliases.");
        Console.WriteLine("Chat inbox, delayed roster, room isolation, ordered sends and queue deadlines passed.");
    }

    private static async Task CheckInboxAsync(IPAddress first, IPAddress second, string roomSecret)
    {
        var dispatcher = new ConcurrentQueue<Action>();
        var shown = new List<string>();
        var inbox = new ChatInbox(dispatcher.Enqueue, message => shown.Add(message.Text));
        var roster = new Dictionary<IPAddress, string> { [first] = "Ming-PC" };
        int port = FreePort(first);
        await using var sender = new RoomChat(first, roomSecret, _ => true, port);
        sender.UpdatePeers(new Dictionary<IPAddress, string> { [second] = "Nova" });
        await using (var receiver = new RoomChat(second, roomSecret, inbox.TryAccept, port))
        {
            receiver.UpdatePeers(roster);
            Check(await sender.SendAsync("刷新前") == 1 && shown.Count == 0,
                "Acceptance can precede rendering when the UI is busy");
        }
        // Simulate a failed roster read replacing the listener before the UI processes the message.
        await using var replacement = new RoomChat(second, roomSecret, inbox.TryAccept, port);
        replacement.UpdatePeers(roster);
        Check(await sender.SendAsync("刷新后") == 1 && dispatcher.Count == 1,
            "A room keeps a single pending dispatch across listener changes");
        while (dispatcher.TryDequeue(out var show)) show();
        Check(shown.SequenceEqual(["刷新前", "刷新后"]), "Both acknowledged messages appear exactly once in order");

        for (int i = 0; i < ChatInbox.Capacity; ++i)
            Check(inbox.TryAccept(new("Ming-PC", i.ToString(), DateTimeOffset.Now)), "Inbox accepts messages up to its limit");
        Check(await sender.SendAsync("队列已满") == 0, "A full inbox does not acknowledge a message");
        inbox.Close();
        Check(await sender.SendAsync("已退房") == 0, "A late arrival after room close receives no acknowledgment");
        var next = new ChatInbox(dispatcher.Enqueue, message => shown.Add(message.Text));
        Check(next.TryAccept(new("Nova", "新房间", DateTimeOffset.Now)), "A new room has its own inbox");
        while (dispatcher.TryDequeue(out var show)) show();
        Check(shown.SequenceEqual(["刷新前", "刷新后", "新房间"]), "An old UI callback cannot show messages in a new room");
    }

    private static async Task CheckDelayedRosterAsync(IPAddress first, IPAddress second, string roomSecret)
    {
        // No periodic poll: the minimized window would next refresh after the delivery deadline.
        int port = FreePort(first);
        var received = new ConcurrentQueue<ChatMessage>();
        var requests = new ConcurrentQueue<long>();
        var members = new Dictionary<IPAddress, string> { [first] = "Ming-PC" };
        var third = IPAddress.Parse("127.0.0.3");
        await using var sender = new RoomChat(first, roomSecret, _ => true, port);
        await using var other = OperatingSystem.IsMacOS() ? null : new RoomChat(third, roomSecret, _ => true, port);
        if (other != null) members.Add(third, "Atlas");
        RoomChat? receiver = null;
        await using var listener = receiver = new RoomChat(second, roomSecret, Collect(received), port, refreshPeers: () =>
        {
            requests.Enqueue(Environment.TickCount64);
            receiver!.UpdatePeers(requests.Count == 1 ? new Dictionary<IPAddress, string>() : members);
        });
        var target = new Dictionary<IPAddress, string> { [second] = "Nova" };
        sender.UpdatePeers(target);
        other?.UpdatePeers(target);
        var sends = new List<Task<int>> { sender.SendAsync("新人消息") };
        if (other != null) sends.Add(other.SendAsync("另一位新人"));
        int[] counts = await Task.WhenAll(sends).WaitAsync(TimeSpan.FromSeconds(5));
        long[] timestamps = requests.ToArray();
        Check(counts.All(count => count == 1) && received.Count == sends.Count,
            "New members can send before the next regular poll even if the first roster refresh misses them");
        Check(timestamps.Length == 2 && timestamps[1] - timestamps[0] >= 800,
            "Unknown members share a rate-limited retry after a stale response");
    }

    private static async Task CheckOrderedDeliveryAsync(IPAddress first, IPAddress second, string roomSecret)
    {
        const string firstText = "第一条", secondText = "第二条";
        var firstReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReceived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var confirmFirst = new ManualResetEventSlim();
        int port = FreePort(first);
        await using var sender = new RoomChat(first, roomSecret, _ => true, port);
        await using var receiver = new RoomChat(second, roomSecret, message =>
        {
            if (message.Text == firstText)
            {
                firstReceived.TrySetResult();
                confirmFirst.Wait(TimeSpan.FromSeconds(4));
            }
            if (message.Text == secondText) secondReceived.TrySetResult();
            return true;
        }, port);
        sender.UpdatePeers(new Dictionary<IPAddress, string> { [second] = "Nova" });
        receiver.UpdatePeers(new Dictionary<IPAddress, string> { [first] = "Ming-PC" });

        var firstSend = sender.SendAsync(firstText);
        try
        {
            await firstReceived.Task.WaitAsync(TimeSpan.FromSeconds(3));
            var secondSend = sender.SendAsync(secondText);
            await Task.WhenAny(secondReceived.Task, Task.Delay(200));
            Check(!secondReceived.Task.IsCompleted, "A second send to the same peer waits for the first acknowledgment");
            confirmFirst.Set();
            Check(await firstSend == 1 && await secondSend == 1 && secondReceived.Task.IsCompleted,
                "Consecutive sends are acknowledged in the recipient's order");
        }
        finally { confirmFirst.Set(); }
    }

    private static async Task CheckQueuedTimeoutAsync(IPAddress first, IPAddress slow, string roomSecret)
    {
        int port = FreePort(first);
        await using var sender = new RoomChat(first, roomSecret, _ => true, port);
        sender.UpdatePeers(new Dictionary<IPAddress, string> { [slow] = "Waiting-PC" });
        using (var listener = new TcpListener(slow, port))
        {
            listener.Start();
            var firstSend = sender.SendAsync("第一条");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(9));
            using var stalled = await listener.AcceptTcpClientAsync(timeout.Token);
            var results = await Task.WhenAll(firstSend, sender.SendAsync("第二条"), sender.SendAsync("第三条"))
                .WaitAsync(timeout.Token);
            Check(results.All(count => count == 0), "Queue wait counts toward each six-second handshake deadline");
        }

        var messages = new ConcurrentQueue<ChatMessage>();
        await using var receiver = new RoomChat(slow, roomSecret, Collect(messages), port);
        receiver.UpdatePeers(new Dictionary<IPAddress, string> { [first] = "Ming-PC" });
        Check(await sender.SendAsync("重新连接") == 1 && messages.Single().Text == "重新连接",
            "A peer can receive the next message immediately after recovering");
    }

    private static async Task CheckSlowPeerIsolationAsync(IPAddress first, IPAddress second, IPAddress slow, string roomSecret)
    {
        var received = new ConcurrentQueue<string>();
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int port = FreePort(first);
        using var slowListener = new TcpListener(slow, port);
        slowListener.Start();
        await using var sender = new RoomChat(first, roomSecret, _ => true, port);
        await using var receiver = new RoomChat(second, roomSecret, message =>
        {
            received.Enqueue(message.Text);
            if (received.Count == 2) arrived.TrySetResult();
            return true;
        }, port);
        sender.UpdatePeers(new Dictionary<IPAddress, string> { [second] = "Nova", [slow] = "Waiting-PC" });
        receiver.UpdatePeers(new Dictionary<IPAddress, string> { [first] = "Ming-PC" });

        var partial = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstSend = sender.SendAsync("第一条", new Progress<int>(count => partial.TrySetResult(count)));
        using var connectionTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        using var stalledConnection = await slowListener.AcceptTcpClientAsync(connectionTimeout.Token);
        var secondSend = sender.SendAsync("第二条");
        await arrived.Task.WaitAsync(connectionTimeout.Token);
        Check(await partial.Task.WaitAsync(connectionTimeout.Token) == 1 && !firstSend.IsCompleted,
            "Healthy peer confirmation is reported while another peer is still waiting");
        Check(!firstSend.IsCompleted && !secondSend.IsCompleted && received.SequenceEqual(["第一条", "第二条"]),
            "A peer that stalls the chat handshake does not delay consecutive sends to healthy peers");

        slowListener.Stop();
        stalledConnection.Dispose();
        Check(await firstSend == 1 && await secondSend == 1, "Only the healthy peer confirms delivery of both messages");
    }

    private static int FreePort(IPAddress address)
    {
        using var listener = new TcpListener(address, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static IPAddress? LocalNetworkAddress() => NetworkInterface.GetAllNetworkInterfaces()
        .Where(network => network.OperationalStatus == OperationalStatus.Up)
        .SelectMany(network => network.GetIPProperties().UnicastAddresses)
        .Select(address => address.Address)
        .FirstOrDefault(address => address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(address));

    private static void Check(bool condition, string name)
    {
        if (!condition) throw new InvalidOperationException(name);
    }
}
