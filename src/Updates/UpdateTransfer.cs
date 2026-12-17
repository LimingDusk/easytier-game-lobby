namespace GameLobby;

internal enum UpdatePhase { Downloading, Retrying, Verifying, Starting }

// Percent measures the staged executable. ReceivedBytes measures the network
// payload, including retransmissions, so it can exceed the planned TotalBytes.
internal readonly record struct UpdateProgress(UpdatePhase Phase, int Percent = 0, int Retry = 0,
    long? DownloadBytes = null, long ReceivedBytes = 0, long? TotalBytes = null,
    long BytesPerSecond = 0, string? Route = null);

internal sealed class UpdateTransfer(IProgress<UpdateProgress>? progress, Func<string> route,
    TimeProvider? clock = null) : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(1);
    private readonly TimeProvider time = clock ?? TimeProvider.System;
    private readonly object gate = new();
    private readonly Queue<(long Timestamp, long Bytes)> samples = new();
    private ITimer? timer;
    private long received, speed;
    private long? total;
    private int percent;
    private bool incremental, disposed;
    private UpdateProgress? last;

    internal void Plan(long bytes, bool incremental, int initialPercent)
    {
        if (progress == null) return;
        lock (gate)
        {
            if (disposed) return;
            this.incremental = incremental;
            total = bytes;
            percent = initialPercent;
            received = speed = 0;
            samples.Clear();
            if (bytes > 0)
            {
                samples.Enqueue((time.GetTimestamp(), 0));
                if (timer == null) timer = time.CreateTimer(_ => Sample(), null, Interval, Interval);
                else timer.Change(Interval, Interval);
            }
            else timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            Report(UpdatePhase.Downloading);
        }
    }

    // All concurrent requests feed one meter. No per-read dispatch to the UI.
    internal void Receive(int bytes)
    {
        if (progress == null || bytes <= 0) return;
        lock (gate)
        {
            if (!disposed) received += bytes;
        }
    }

    internal void Staged(int percent)
    {
        if (progress == null) return;
        lock (gate)
        {
            if (disposed || this.percent == percent) return;
            this.percent = percent;
            Report(UpdatePhase.Downloading);
        }
    }

    internal void Retry(int attempt)
    {
        lock (gate)
        {
            if (!disposed) Report(UpdatePhase.Retrying, attempt);
        }
    }

    internal void Verify()
    {
        lock (gate)
        {
            if (disposed) return;
            timer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            samples.Clear();
            speed = 0;
            percent = 100;
            Report(UpdatePhase.Verifying);
        }
    }

    private void Sample()
    {
        lock (gate)
        {
            if (disposed || samples.Count == 0) return;
            long now = time.GetTimestamp();
            while (samples.Count > 1 && time.GetElapsedTime(samples.Peek().Timestamp, now) > Window)
                samples.Dequeue();
            var start = samples.Peek();
            double seconds = time.GetElapsedTime(start.Timestamp, now).TotalSeconds;
            if (seconds < Interval.TotalSeconds / 2) return; // A queued tick from the previous plan.
            speed = (long)((received - start.Bytes) / seconds);
            samples.Enqueue((now, received));
            if (last is { Phase: UpdatePhase.Retrying } retry && retry.ReceivedBytes == received) return;
            try { Report(UpdatePhase.Downloading); }
            catch (Exception error)
            {
                // A failed UI notification must not crash the timer thread.
                samples.Clear();
                System.Diagnostics.Trace.TraceWarning("Update progress callback failed: " + error.GetType().Name);
            }
        }
    }

    // Serialize reports with mutations so a delayed sampling tick cannot publish
    // an obsolete percentage after a retry, a fallback or disposal.
    private void Report(UpdatePhase phase, int retry = 0)
    {
        if (progress == null) return;
        var update = new UpdateProgress(phase, percent, retry, incremental ? total : null,
            received, total, phase == UpdatePhase.Retrying ? 0 : speed, route());
        if (last == update) return;
        last = update;
        progress.Report(update);
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            timer?.Dispose();
        }
    }
}
