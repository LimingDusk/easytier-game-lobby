namespace GameLobby;

// One inbox belongs to a room, even when its TCP listener has to be replaced.
internal sealed class ChatInbox(Action<Action> post, Action<ChatMessage> show)
{
    internal const int Capacity = 120;

    private readonly Queue<ChatMessage> pending = new();
    private bool closed;

    public bool TryAccept(ChatMessage message)
    {
        bool schedule;
        lock (pending)
        {
            if (closed || pending.Count >= Capacity) return false;
            schedule = pending.Count == 0;
            pending.Enqueue(message);
        }
        if (schedule) post(Drain);
        return true;
    }

    // Drain and Close run on the UI thread. Limit each dispatch to one batch.
    private void Drain()
    {
        ChatMessage[] batch;
        lock (pending)
        {
            batch = pending.ToArray();
            pending.Clear();
        }
        foreach (var message in batch)
        {
            if (closed) return;
            show(message);
        }
    }

    public void Close()
    {
        lock (pending)
        {
            closed = true;
            pending.Clear();
        }
    }
}
