using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using GameLobby;

internal static class ParallelChecks
{
    private const int Size = 64 * 1024, Prefix = 3 * Size;
    private static readonly int[] MissingStarts = [3, 7, 9, 11, 13];
    private enum Scenario { Reverse, Pause, PauseReader, BadRange }

    public static async Task RunAsync()
    {
        // Reuse the zero block from a one-block launcher. The first missing
        // range spans blocks 3, 4, 5 so a reader can pause mid-range.
        const string tag = "v0.4.5";
        var image = new byte[15 * Size];
        var blocks = new List<UpdateBlock>();
        for (int i = 0; i < image.Length / Size; i++)
        {
            if (i % 2 != 0 || i == 4) Array.Fill(image, (byte)i, i * Size, Size);
            blocks.Add(new(Size, Digest(image.AsSpan(i * Size, Size))));
        }
        var manifest = new UpdateBlockManifest(1, tag, image.Length, Digest(image), blocks);
        byte[] json = JsonSerializer.SerializeToUtf8Bytes(manifest);
        var package = new UpdatePackage(tag, image.Length, manifest.Sha256, new(json.Length, Digest(json)));
        string path = Path.GetTempFileName();
        try
        {
            File.WriteAllBytes(path, image[..Size]);
            foreach (var scenario in Enum.GetValues<Scenario>())
                await RunScenarioAsync(scenario, path, image, json, package);
        }
        finally { File.Delete(path); }
        Console.WriteLine("Parallel ranges, ordered staging, cancellation and drained range fallback passed.");
    }

    private static async Task RunScenarioAsync(Scenario scenario, string path, byte[] image, byte[] json, UpdatePackage package)
    {
        var server = new RangeServer(image, json, scenario);
        using var updater = new GitHubUpdates(server);
        using var destination = new MemoryStream();
        destination.Write(image.AsSpan(0, Prefix));
        destination.Write(new byte[19]); // An interrupted block must be discarded before appending.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var pause = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token);
        var reports = new ConcurrentQueue<UpdateProgress>();
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var download = updater.DownloadAsync(package, destination, new InlineProgress(report =>
        {
            reports.Enqueue(report);
            if (report.Percent == (Prefix + Size) * 100 / image.Length) committed.TrySetResult();
        }), pause.Token, path);
        try
        {
            // Wait for actual overlap, then deterministically control the response order.
            await Task.WhenAny(server.WindowFull.Task, download).WaitAsync(timeout.Token);
            if (!server.WindowFull.Task.IsCompleted)
            {
                await download;
                throw new InvalidOperationException("The three initial ranges did not overlap");
            }
            if (scenario != Scenario.BadRange)
            {
                await server.ReleaseAsync(2, timeout.Token);
                await server.ReleaseAsync(1, timeout.Token);
                Check(server.Requests.Count == 3, "Completed ranges waiting for the first block must still occupy the window");
                Check(destination.ToArray().SequenceEqual(image[..Prefix]), "Out-of-order completions must preserve the exact prefix");
            }
            if (scenario != Scenario.Pause) await server.ReleaseAsync(0, timeout.Token);
            if (scenario == Scenario.PauseReader) await committed.Task.WaitAsync(timeout.Token);
            bool pausing = scenario is Scenario.Pause or Scenario.PauseReader;
            if (pausing) pause.Cancel();
            try
            {
                await download.WaitAsync(timeout.Token);
                Check(!pausing, "Cancellation of the first range was ignored");
            }
            catch (OperationCanceledException) when (pausing && !timeout.IsCancellationRequested) { }

            Check(server.Active == 0 && !server.ExceededLimit, "No range may outlive the download or exceed the worker limit");
            if (pausing)
            {
                int length = scenario == Scenario.PauseReader ? Prefix + Size : Prefix;
                Check(server.Resumes == 0 && server.Cancelled == 1 && destination.ToArray().SequenceEqual(image[..length]),
                    "Pausing must retain exactly the verified prefix without falling back");
                return;
            }
            if (scenario == Scenario.BadRange)
                Check(server.Resumes == 1 && server.Cancelled == 2, "A bad range must stop the outstanding prefetches before resume");
            else
            {
                Check(server.Resumes == 0 && server.Requests.Order().SequenceEqual(MissingStarts),
                    "Every missing range must be fetched exactly once, excluding staged and local blocks");
                var final = reports.Last();
                Check(final.Phase == UpdatePhase.Verifying && final.Percent == 100 &&
                    final.ReceivedBytes == 7 * Size && final.TotalBytes == 7 * Size,
                    "The meter should count only fetched executable bytes, not the manifest, staged or local blocks");
            }
            Check(destination.ToArray().SequenceEqual(image), "The reconstructed executable differs from the release");
        }
        catch (OperationCanceledException error) when (timeout.IsCancellationRequested)
        {
            throw new TimeoutException($"Parallel transfer stalled ({scenario}, requests={server.Requests.Count})", error);
        }
        finally { pause.Cancel(); }
    }

    private sealed class RangeServer(byte[] image, byte[] json, Scenario scenario) : HttpMessageHandler
    {
        private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource[] release = [Signal(), Signal(), Signal()];
        private readonly TaskCompletionSource[] finished = [Signal(), Signal(), Signal()];
        public TaskCompletionSource WindowFull { get; } = Signal();
        public ConcurrentQueue<int> Requests { get; } = new();
        public int Active, Cancelled, Resumes;
        public bool ExceededLimit;

        public Task ReleaseAsync(int index, CancellationToken token)
        {
            release[index].TrySetResult();
            return finished[index].Task.WaitAsync(token);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (request.RequestUri!.AbsolutePath.EndsWith(GitHubUpdates.ManifestAssetName, StringComparison.Ordinal))
                return new(HttpStatusCode.OK) { Content = new ByteArrayContent(json) };
            var range = request.Headers.Range?.Ranges.Single();
            if (range is { From: Prefix, To: null })
            {
                Check(scenario == Scenario.BadRange && Volatile.Read(ref Active) == 0,
                    "Fallback must drain prefetched requests before resuming from the first invalid block");
                Interlocked.Increment(ref Resumes);
                return Part(Prefix, image.Length - 1);
            }
            if (range is not { From: long start, To: long end } || start < Prefix || end >= image.Length ||
                start % Size != 0 || end != start + (start == Prefix ? 3 : 1) * Size - 1)
                throw new InvalidOperationException("Expected one bounded range per span of missing blocks");
            int block = (int)start / Size, index = Array.IndexOf(MissingStarts, block);
            Check(index >= 0, "A staged or reusable block was requested");
            Requests.Enqueue(block);
            int active = Interlocked.Increment(ref Active);
            if (active > 3) ExceededLimit = true;
            if (active == 3) WindowFull.TrySetResult();
            try
            {
                if (index < release.Length) await release[index].Task.WaitAsync(token);
                var response = Part((int)start, (int)end, index);
                if (scenario == Scenario.BadRange && index == 0)
                    response.Content.Headers.ContentRange = new ContentRangeHeaderValue(start - 1, end - 1, image.Length);
                return response;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                Interlocked.Increment(ref Cancelled);
                throw;
            }
            finally { Interlocked.Decrement(ref Active); }
        }

        private HttpResponseMessage Part(int first, int last, int index = -1)
        {
            HttpContent content = scenario == Scenario.PauseReader && index == 0
                ? new StreamContent(new PausedReader(image[Prefix..(Prefix + Size + 17)], this))
                : new TrackedContent(image, first, last - first + 1,
                    index >= 0 && index < finished.Length ? finished[index] : null);
            content.Headers.ContentLength = last - first + 1;
            content.Headers.ContentRange = new ContentRangeHeaderValue(first, last, image.Length);
            return new(HttpStatusCode.PartialContent) { Content = content };
        }

        // ReleaseAsync waits for body consumption, not merely header arrival.
        private sealed class TrackedContent(byte[] data, int offset, int length, TaskCompletionSource? done)
            : ByteArrayContent(data, offset, length)
        {
            protected override void Dispose(bool disposing)
            {
                base.Dispose(disposing);
                if (disposing) done?.TrySetResult();
            }
        }

        private sealed class PausedReader(byte[] prefix, RangeServer server) : MemoryStream(prefix)
        {
            public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
            {
                if (Position < Length) return await base.ReadAsync(buffer, token);
                server.finished[0].TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                finally { Interlocked.Increment(ref server.Cancelled); }
                throw new InvalidOperationException("Stalled range unexpectedly completed");
            }
        }
    }

    private static string Digest(ReadOnlySpan<byte> bytes) => Convert.ToHexString(SHA256.HashData(bytes));

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
