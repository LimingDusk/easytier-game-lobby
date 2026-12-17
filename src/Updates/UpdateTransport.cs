using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;

namespace GameLobby;

// One instance per download. The caller owns the HttpClient and its connection pool.
internal sealed class UpdateTransport
{
    private const string Origin = GitHubUpdates.RepositoryUrl + "/releases/download/";
    private readonly HttpClient client;
    private readonly TimeSpan headerTimeout;
    private readonly Uri[] mirrors;
    private int current;
    private readonly ConcurrentDictionary<Uri, AssetLink> links = new();

    private sealed class AssetLink
    {
        public readonly SemaphoreSlim Discovery = new(1, 1);
        public Uri? Resolved;
    }

    internal static SocketsHttpHandler CreateHandler() => new()
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        ConnectTimeout = TimeSpan.FromSeconds(5),
        MaxConnectionsPerServer = 4,
        PooledConnectionIdleTimeout = TimeSpan.FromMinutes(2),
        PooledConnectionLifetime = TimeSpan.FromMinutes(10)
    };

    // Mirror roots come only from the application, never the release metadata.
    // Each must serve <root>/<tag>/<filename> directly, without redirects.
    internal UpdateTransport(HttpClient client, IReadOnlyList<Uri>? mirrors = null, TimeSpan? headerTimeout = null)
    {
        this.client = client;
        this.headerTimeout = headerTimeout ?? TimeSpan.FromSeconds(12);
        this.mirrors = mirrors?.Select(ValidateMirror).Distinct().ToArray() ?? [];
    }

    private static Uri ValidateMirror(Uri root)
    {
        if (!root.IsAbsoluteUri || root.Scheme != Uri.UriSchemeHttps || !root.IsDefaultPort ||
            root.UserInfo.Length != 0 || root.Query.Length != 0 || root.Fragment.Length != 0 ||
            root.HostNameType != UriHostNameType.Dns || root.IsLoopback)
            throw new ArgumentException("更新镜像地址必须为可信的 HTTPS 目录。", nameof(root));
        return new Uri(root.AbsoluteUri.TrimEnd('/') + "/");
    }

    internal bool HasAlternate => Volatile.Read(ref current) < mirrors.Length;
    internal string Route
    {
        get
        {
            int index = Volatile.Read(ref current);
            return index < mirrors.Length ? mirrors[index].IdnHost : "GitHub";
        }
    }

    // Late failures from other ranges cannot advance the new route a second time.
    internal bool ReportFailure(Uri initial, HttpResponseMessage? response = null)
    {
        int index = Volatile.Read(ref current);
        Uri? source = response?.RequestMessage?.RequestUri;
        if (index < mirrors.Length)
        {
            if (source == null || source == new Uri(mirrors[index], AssetPath(initial)))
                Interlocked.CompareExchange(ref current, index + 1, index);
            return true;
        }
        if (source != null && source != initial && !IsAssetHost(source)) return true;
        if (links.TryGetValue(initial, out var link))
        {
            var resolved = Volatile.Read(ref link.Resolved);
            if (source == null || source == resolved) Interlocked.CompareExchange(ref link.Resolved, null, resolved);
        }
        return false;
    }

    internal async Task<HttpResponseMessage> OpenAsync(Uri initial, RangeHeaderValue? range, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string path = AssetPath(initial);
        while (true)
        {
            int index = Volatile.Read(ref current);
            if (index == mirrors.Length)
                return await OpenGitHubAsync(initial, range, token).ConfigureAwait(false);
            try
            {
                var response = await SendAsync(new Uri(mirrors[index], path), range, token).ConfigureAwait(false);
                if (response.StatusCode == (range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent))
                    return response;
                response.Dispose();
            }
            catch (HttpRequestException) { }
            token.ThrowIfCancellationRequested();
            Interlocked.CompareExchange(ref current, index + 1, index);
        }
    }

    private static string AssetPath(Uri initial)
    {
        if (initial.IsAbsoluteUri && initial.AbsoluteUri.StartsWith(Origin, StringComparison.Ordinal))
        {
            string path = initial.AbsoluteUri[Origin.Length..];
            int slash = path.IndexOf('/');
            if (slash > 0 && ReleaseVersion.TryParse(Uri.UnescapeDataString(path[..slash]), out _) &&
                path[(slash + 1)..] is GitHubUpdates.AssetName or GitHubUpdates.ManifestAssetName)
                return path;
        }
        throw new InvalidDataException("更新包下载地址无效。");
    }

    private static bool IsAssetHost(Uri uri) => uri.Host is "release-assets.githubusercontent.com" or "objects.githubusercontent.com";

    private async Task<HttpResponseMessage> OpenGitHubAsync(Uri initial, RangeHeaderValue? range, CancellationToken token)
    {
        var link = links.GetOrAdd(initial, static _ => new AssetLink());
        // Give the first request a short head start to discover the signed URL.
        // A slow first response must not stall all other ranges.
        bool discover = Volatile.Read(ref link.Resolved) == null &&
            await link.Discovery.WaitAsync(TimeSpan.FromMilliseconds(1200), token).ConfigureAwait(false);
        var previous = Volatile.Read(ref link.Resolved);
        if (discover && previous != null)
        {
            link.Discovery.Release();
            discover = false;
        }
        var address = previous ?? initial;
        bool refresh = address != initial;
        try
        {
            for (int i = 0; i < 5; i++)
            {
                var response = await SendAsync(address, range, token).ConfigureAwait(false);
                if (response.IsSuccessStatusCode || range != null && response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
                {
                    Interlocked.CompareExchange(ref link.Resolved, address, previous);
                    return response;
                }
                using (response)
                {
                    // An expired signed URL gets one fresh redirect from the original release.
                    if (refresh && (int)response.StatusCode is 400 or 401 or 403 or 404 or 410 or 618)
                    {
                        Interlocked.CompareExchange(ref link.Resolved, null, previous);
                        previous = Volatile.Read(ref link.Resolved);
                        address = previous ?? initial;
                        refresh = false;
                        continue;
                    }
                    if (response.StatusCode is not (HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                        HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect))
                        response.EnsureSuccessStatusCode();
                    if (response.Headers.Location is not { } location || !Uri.TryCreate(address, location, out var next) ||
                        next.Scheme != Uri.UriSchemeHttps || !next.IsDefaultPort || next.UserInfo.Length != 0 ||
                        next.Fragment.Length != 0 || (next != initial && !IsAssetHost(next)))
                        throw new InvalidDataException("更新下载跳转到了无法验证的地址。");
                    address = next;
                    // Other ranges can start as soon as GitHub supplies an approved
                    // destination. Do not wait for the first CDN response headers.
                    if (discover && address != initial)
                    {
                        if (ReferenceEquals(Interlocked.CompareExchange(ref link.Resolved, address, previous), previous))
                            previous = address;
                        discover = false;
                        link.Discovery.Release();
                    }
                }
            }
            throw new InvalidDataException("更新下载跳转次数过多。");
        }
        catch
        {
            Interlocked.CompareExchange(ref link.Resolved, null, previous);
            throw;
        }
        finally { if (discover) link.Discovery.Release(); }
    }

    private async Task<HttpResponseMessage> SendAsync(Uri address, RangeHeaderValue? range, CancellationToken token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, address)
        {
            Version = HttpVersion.Version20, VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
        };
        request.Headers.AcceptEncoding.ParseAdd("identity");
        if (address.Host == "github.com") request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };
        if (range != null) request.Headers.Range = range;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(headerTimeout);
        try
        {
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
            if (timeout.IsCancellationRequested)
            {
                response.Dispose();
                timeout.Token.ThrowIfCancellationRequested();
            }
            response.RequestMessage ??= request;
            return response;
        }
        catch (Exception error) when (token.IsCancellationRequested && error is IOException or HttpRequestException)
        { throw new OperationCanceledException("更新下载已取消。", error, token); }
        catch (IOException error) { throw new HttpRequestException("连接下载服务器时中断。", error); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        { throw new HttpRequestException("等待下载响应超时。", error); }
    }
}
