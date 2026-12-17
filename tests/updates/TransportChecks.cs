using System.Net;
using System.Net.Http.Headers;
using GameLobby;

internal static class TransportChecks
{
    private static readonly Uri Asset = new($"{GitHubUpdates.RepositoryUrl}/releases/download/v0.4.5/{GitHubUpdates.AssetName}");
    private static readonly Uri Primary = new("https://first.example/download");
    private static readonly Uri Backup = new("https://second.example/packages/");
    private static readonly RangeHeaderValue Part = new(100, 200);

    public static async Task RunAsync()
    {
        using var pool = UpdateTransport.CreateHandler();
        Check(!pool.AllowAutoRedirect && !pool.UseCookies && pool.MaxConnectionsPerServer is >= 3 and <= 8 &&
              pool.ConnectTimeout > TimeSpan.Zero && pool.ConnectTimeout < TimeSpan.FromSeconds(12) &&
              pool.PooledConnectionLifetime > pool.PooledConnectionIdleTimeout &&
              pool.PooledConnectionIdleTimeout > TimeSpan.Zero, "Bounded reusable connections");
        await CheckGitHubAsync();
        await CheckRoutesAsync();
        await CheckTimeoutAsync();
        Console.WriteLine("Shared release redirects, expiry recovery, trusted failover, timeouts and cancellation passed.");
    }

    private static async Task CheckGitHubAsync()
    {
        int lookups = 0, cdnRequests = 0;
        var concurrent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        bool firstExpired = false, allExpired = false;
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            Check(request.Headers.Range?.ToString() == Part.ToString() &&
                  request.Headers.AcceptEncoding.Single().Value == "identity", "Preserve the selected bytes on every hop");
            if (request.RequestUri == Asset)
            {
                int id = Interlocked.Increment(ref lookups);
                await Task.Delay(15, token);
                return Redirect($"https://release-assets.githubusercontent.com/object?link={id}");
            }
            Check(request.RequestUri?.Host == "release-assets.githubusercontent.com", "Expected an approved release host");
            if (Interlocked.Increment(ref cdnRequests) == 3) concurrent.TrySetResult();
            await concurrent.Task.WaitAsync(TimeSpan.FromSeconds(4), token);
            return new HttpResponseMessage(allExpired || firstExpired && request.RequestUri!.Query == "?link=1"
                ? HttpStatusCode.Forbidden : HttpStatusCode.PartialContent);
        }));
        var transport = new UpdateTransport(client);
        var responses = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ => transport.OpenAsync(Asset, Part, default)));
        foreach (var response in responses) response.Dispose();
        Check(lookups == 1, "Concurrent ranges reuse the first GitHub redirect");
        firstExpired = true;
        using var refreshed = await transport.OpenAsync(Asset, Part, default);
        Check(lookups == 2 && refreshed.RequestMessage?.RequestUri?.Query == "?link=2",
            "Refresh an expired cached link from GitHub");
        allExpired = true;
        try
        {
            using var response = await transport.OpenAsync(Asset, Part, default);
            throw new InvalidOperationException("An expired token cannot be retried indefinitely");
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.Forbidden) { }
        Check(lookups == 3, "Refresh an expired cached link only once");
        allExpired = false;
        using var fresh = await transport.OpenAsync(Asset, Part, default);
        Check(lookups == 4, "An unsuccessful redirect is discarded");
        transport.ReportFailure(Asset, fresh);
        using var resumed = await transport.OpenAsync(Asset, Part, default);
        Check(lookups == 5, "A broken response body invalidates the cached link");
        using var separate = await new UpdateTransport(client).OpenAsync(Asset, Part, default);
        Check(lookups == 6, "Signed links do not outlive their download");
    }

    private static async Task CheckRoutesAsync()
    {
        var attempts = new List<Uri>();
        using var client = new HttpClient(new Handler((request, _) =>
        {
            var uri = request.RequestUri!;
            attempts.Add(uri);
            Check(request.Headers.Range?.ToString() == Part.ToString(), "A route switch retains the range");
            if (uri.Host == Backup.Host) return Task.FromResult(Redirect("https://unknown.example/asset"));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.PartialContent));
        }));
        foreach (var invalid in new[] { "http://bad.example", "https://user@bad.example", "https://bad.example:8080",
                    "https://bad.example?q=1", "https://bad.example/#tag", "https://127.0.0.1", "/relative" })
        {
            try { _ = new UpdateTransport(client, [new Uri(invalid, UriKind.RelativeOrAbsolute)]); }
            catch (ArgumentException) { continue; }
            throw new InvalidOperationException("Accepted an invalid mirror root");
        }
        var transport = new UpdateTransport(client, [Primary, Backup]);
        using var first = await transport.OpenAsync(Asset, Part, default);
        Check(attempts.Single().AbsoluteUri == $"{Primary}/v0.4.5/{GitHubUpdates.AssetName}" && transport.HasAlternate,
            "A mirror serves the exact tag and filename");
        Check(transport.ReportFailure(Asset, first) && transport.ReportFailure(Asset, first) &&
              transport.Route == Backup.Host, "Overlapping failures advance only once");
        using var last = await transport.OpenAsync(Asset, Part, default);
        Check(attempts.Count == 3 && attempts[1].Host == Backup.Host && attempts[2] == Asset &&
              !transport.HasAlternate && transport.Route == "GitHub", "Ignore mirror redirects and fall back to the official URL");
        using var next = await transport.OpenAsync(Asset, Part, default);
        Check(attempts.Count == 4 && attempts[3] == Asset, "Do not retry a failed mirror on every block");
    }

    private static async Task CheckTimeoutAsync()
    {
        int origins = 0;
        using var cancel = new CancellationTokenSource();
        using var client = new HttpClient(new Handler(async (request, token) =>
        {
            if (request.RequestUri == Asset) origins++;
            else await Task.Delay(Timeout.InfiniteTimeSpan, token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }));
        var transport = new UpdateTransport(client, [Primary], TimeSpan.FromMilliseconds(60));
        using var response = await transport.OpenAsync(Asset, null, default).WaitAsync(TimeSpan.FromSeconds(3));
        Check(origins == 1 && transport.Route == "GitHub", "Header timeout fails over");
        transport = new UpdateTransport(client, [Primary]);
        cancel.CancelAfter(30);
        try
        {
            using var cancelled = await transport.OpenAsync(Asset, null, cancel.Token);
            throw new InvalidOperationException("Expected caller cancellation");
        }
        catch (OperationCanceledException) when (cancel.IsCancellationRequested) { }
        Check(origins == 1 && transport.Route == Primary.Host, "Pausing never advances the route");
    }

    private static HttpResponseMessage Redirect(string address) =>
        new(HttpStatusCode.Found) { Headers = { Location = new Uri(address) } };

    private static void Check(bool ok, string condition)
    {
        if (!ok) throw new InvalidOperationException(condition);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            send(request, token);
    }
}
