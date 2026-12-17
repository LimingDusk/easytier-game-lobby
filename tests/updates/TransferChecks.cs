using GameLobby;

internal static class TransferChecks
{
    public static void Run()
    {
        var clock = new ManualClock();
        var reports = new List<UpdateProgress>();
        string route = "GitHub";
        using var meter = new UpdateTransfer(new InlineProgress(reports.Add), () => route, clock);
        meter.Plan(4096, incremental: true, initialPercent: 10);
        Parallel.For(0, 128, _ => meter.Receive(8));
        Check(reports.Count == 1, "Per-read progress flooded the UI");
        clock.Tick();
        Check(reports[^1] is { ReceivedBytes: 1024, BytesPerSecond: 4096, Percent: 10,
            TotalBytes: 4096, DownloadBytes: 4096, Route: "GitHub" }, "Concurrent throughput was not aggregated");

        for (int i = 0; i < 500; ++i) meter.Staged(80);
        Check(reports.Count == 3 && reports[^1] is { Percent: 80, ReceivedBytes: 1024 },
            "Reused blocks inflated network progress");
        for (int i = 0; i < 4; ++i) clock.Tick();
        Check(reports[^1].BytesPerSecond == 0, "A stalled transfer kept showing a stale speed");
        meter.Retry(1);
        clock.Tick();
        Check(reports[^1] is { Phase: UpdatePhase.Retrying, Percent: 80, Retry: 1 },
            "An idle sample hid the retry");
        route = "Mirror";
        meter.Receive(4096);
        clock.Tick();
        Check(reports[^1] is { ReceivedBytes: 5120, TotalBytes: 4096, Route: "Mirror",
            Phase: UpdatePhase.Downloading, BytesPerSecond: 4096 }, "Retransmission or route change was not recorded");

        meter.Plan(1024, incremental: false, initialPercent: 80);
        Check(reports[^1] is { DownloadBytes: null, TotalBytes: 1024, ReceivedBytes: 0, BytesPerSecond: 0 },
            "A fallback must start a fresh transfer plan");
        meter.Receive(1024);
        meter.Staged(100);
        meter.Verify();
        clock.Tick();
        Check(!clock.Enabled && reports[^1] is { Phase: UpdatePhase.Verifying, Percent: 100, ReceivedBytes: 1024, BytesPerSecond: 0 },
            "A delayed sample overrode verification");
        meter.Plan(0, incremental: true, initialPercent: 0);
        meter.Staged(100);
        clock.Tick();
        Check(reports[^1] is { DownloadBytes: 0, TotalBytes: 0, ReceivedBytes: 0, BytesPerSecond: 0 },
            "A local-only rebuild should have no network traffic");
        meter.Plan(1024, incremental: false, initialPercent: 0);
        Check(clock.Enabled, "Sampling must restart after a previous verification");
        meter.Receive(512);
        int count = reports.Count;
        meter.Dispose();
        clock.Tick();
        meter.Staged(50);
        meter.Verify();
        Check(clock.Disposed && reports.Count == count, "Progress arrived after the transfer was disposed");
        Console.WriteLine("Concurrent download speed, stalls, fallback and progress lifecycle passed.");
    }

    private static void Check(bool ok, string issue)
    {
        if (!ok) throw new InvalidOperationException(issue);
    }

    private sealed class ManualClock : TimeProvider, ITimer
    {
        private long now;
        private Action? tick;
        public bool Disposed { get; private set; }
        public bool Enabled { get; private set; }
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => now;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Change(dueTime, period);
            tick = () => callback(state);
            return this;
        }

        public void Tick()
        {
            now += 250;
            tick?.Invoke(); // Also models a callback queued before Dispose.
        }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            Enabled = dueTime != Timeout.InfiniteTimeSpan;
            Check(!Enabled || dueTime == period && period == TimeSpan.FromMilliseconds(250), "Unexpected sampling interval");
            return true;
        }
        public void Dispose() => Disposed = true;
        public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
    }
}
