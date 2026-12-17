using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;

namespace GameLobby;

internal sealed class GitHubUpdates : IDisposable
{
    internal const string RepositoryUrl = "https://github.com/LimingDusk/easytier-game-lobby";
    internal const string AssetName = "GameLobby-win-x64.exe";
    internal const string ManifestAssetName = "GameLobby-win-x64.blocks.json";
    internal const int DownloadRetries = 3;
    internal const int ParallelRanges = 3;
    private const int MaximumRangeSize = 8 * 1024 * 1024;
    private const string ReleasesApi = "https://api.github.com/repos/LimingDusk/easytier-game-lobby/releases?per_page=30";
    private readonly HttpClient client;
    private readonly TimeSpan readIdleTimeout;
    private readonly IReadOnlyList<Uri> mirrors;

    // One connection pool per updater, one set of retry and route decisions per package.
    private sealed class DownloadSession(UpdateTransport transport, UpdateTransfer meter)
    {
        private int attempts;
        public UpdateTransport Transport => transport;
        public UpdateTransfer Meter => meter;

        internal async Task<bool> RetryAsync(HttpRequestException error, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Retryable(error.StatusCode)) return false;
            int attempt = Interlocked.Increment(ref attempts);
            if (attempt > DownloadRetries) return false;
            meter.Retry(attempt);
            await Task.Delay(TimeSpan.FromMilliseconds(500 * attempt), cancellationToken).ConfigureAwait(false);
            return true;
        }
    }

    private sealed class BlockComparer : IEqualityComparer<UpdateBlock>
    {
        internal static readonly BlockComparer Instance = new();

        public bool Equals(UpdateBlock? first, UpdateBlock? second) => ReferenceEquals(first, second) ||
            first is not null && second is not null && first.Size == second.Size &&
            StringComparer.OrdinalIgnoreCase.Equals(first.Sha256, second.Sha256);

        public int GetHashCode(UpdateBlock block) =>
            HashCode.Combine(block.Size, StringComparer.OrdinalIgnoreCase.GetHashCode(block.Sha256));
    }

    // Only add operator-controlled HTTPS release roots here. Metadata always comes from GitHub.
    public GitHubUpdates() : this(UpdateTransport.CreateHandler(), mirrors: []) { }

    internal GitHubUpdates(HttpMessageHandler handler, TimeSpan? readIdleTimeout = null, IReadOnlyList<Uri>? mirrors = null)
    {
        this.mirrors = mirrors?.ToArray() ?? [];
        this.readIdleTimeout = readIdleTimeout ?? TimeSpan.FromSeconds(15);
        client = new(handler) { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 2 * 1024 * 1024 };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("EasyTierGameLobby");
    }

    public async Task<UpdatePackage?> CheckAsync(ReleaseVersion current, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, ReleasesApi);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        using var response = await client.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        using var document = await JsonDocument.ParseAsync(
            await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false),
            cancellationToken: cancellationToken).ConfigureAwait(false);

        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("GitHub 返回了无法读取的发行列表。");

        var latest = current;
        UpdatePackage? selected = null;
        foreach (var release in document.RootElement.EnumerateArray())
        {
            string? tag = StringProperty(release, "tag_name");
            if (!ReleaseVersion.TryParse(tag, out var version) || version.CompareTo(latest) <= 0 ||
                !BooleanProperty(release, "draft", false) ||
                (!current.IsPrerelease && (version.IsPrerelease || !BooleanProperty(release, "prerelease", false))) ||
                !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
                continue;

            if (FindAsset(assets, tag!, AssetName, UpdatePackage.MaximumSize) is not { } executable) continue;
            var manifest = FindAsset(assets, tag!, ManifestAssetName, UpdateBlockManifest.MaximumManifestSize);
            selected = new UpdatePackage(tag!, executable.Size, executable.Sha256,
                manifest is { } file ? new UpdateManifestAsset(file.Size, file.Sha256) : null);
            latest = version;
        }
        return selected;
    }

    private static (long Size, string Sha256)? FindAsset(JsonElement assets, string tag, string name, long maximumSize)
    {
        string expectedUrl = DownloadAddress(tag, name).AbsoluteUri;
        foreach (var asset in assets.EnumerateArray())
        {
            string? digest = StringProperty(asset, "digest");
            if (StringProperty(asset, "name") != name || StringProperty(asset, "state") != "uploaded" ||
                StringProperty(asset, "browser_download_url") != expectedUrl || digest is null ||
                !digest.StartsWith("sha256:", StringComparison.Ordinal) || !UpdatePackage.ValidDigest(digest[7..]) ||
                !asset.TryGetProperty("size", out var sizeValue) || sizeValue.ValueKind != JsonValueKind.Number ||
                !sizeValue.TryGetInt64(out long size) || size < 1 || size > maximumSize)
                continue;

            return (size, digest[7..].ToUpperInvariant());
        }
        return null;
    }

    public async Task DownloadAsync(UpdatePackage package, Stream destination, IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken, string? baseExecutable = null)
    {
        if (!package.IsValid()) throw new InvalidDataException("更新包信息无效。");
        cancellationToken.ThrowIfCancellationRequested();
        if (destination.Length > package.Size) destination.SetLength(0);

        var transport = new UpdateTransport(client, mirrors);
        using var meter = new UpdateTransfer(progress, () => transport.Route);
        var session = new DownloadSession(transport, meter);
        if (destination.Length < package.Size && package.Manifest is not null &&
            await TryDownloadBlocksAsync(package, destination, baseExecutable, session, cancellationToken).ConfigureAwait(false) &&
            await VerifyDownloadAsync(package, destination, meter, cancellationToken).ConfigureAwait(false))
            return;

        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            await DownloadRemainderAsync(package, destination, session, cancellationToken).ConfigureAwait(false);
            if (await VerifyDownloadAsync(package, destination, meter, cancellationToken).ConfigureAwait(false)) return;
            if (!transport.ReportFailure(DownloadAddress(package.Tag)))
                throw new InvalidDataException("更新包未通过 SHA-256 校验，重试时会重新下载。");
        }
    }

    private async Task DownloadRemainderAsync(UpdatePackage package, Stream destination, DownloadSession session,
        CancellationToken cancellationToken)
    {
        bool restarted = false;
        var address = DownloadAddress(package.Tag);
        session.Meter.Plan(package.Size - destination.Length, false, Percent(destination.Length, package.Size));
        while (destination.Length < package.Size)
        {
            long offset = destination.Length;
            HttpResponseMessage? response = null;
            try
            {
                var wanted = offset == 0 ? null : new RangeHeaderValue(offset, null);
                response = await session.Transport.OpenAsync(address, wanted, cancellationToken).ConfigureAwait(false);
                if (DownloadRange(response, offset, package.Size) is not { } range)
                {
                    if (session.Transport.ReportFailure(address, response)) continue;
                    if (restarted) throw new InvalidDataException("服务器多次返回无效的更新数据范围，请稍后重试。");
                    restarted = true;
                    destination.SetLength(0);
                    session.Meter.Plan(package.Size, false, 0);
                    continue;
                }
                if (range.Start == 0 && offset != 0)
                {
                    if (session.Transport.HasAlternate && session.Transport.ReportFailure(address, response)) continue;
                    session.Meter.Plan(package.Size, false, 0);
                }
                await CopyRangeAsync(response.Content, destination, range, package.Size, session, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (HttpRequestException error)
            {
                if (response != null && session.Transport.ReportFailure(address, response)) continue;
                response?.Dispose();
                response = null;
                if (!await session.RetryAsync(error, cancellationToken).ConfigureAwait(false)) throw;
            }
            catch (InvalidDataException)
            {
                if (response == null || !session.Transport.ReportFailure(address, response)) throw;
            }
            finally { response?.Dispose(); }
        }
    }

    private static async Task<bool> VerifyDownloadAsync(UpdatePackage package, Stream destination,
        UpdateTransfer meter, CancellationToken cancellationToken)
    {
        meter.Verify();
        destination.Position = 0;
        var digest = await SHA256.HashDataAsync(destination, cancellationToken).ConfigureAwait(false);
        if (destination.Length == package.Size &&
            string.Equals(Convert.ToHexString(digest), package.Sha256, StringComparison.OrdinalIgnoreCase)) return true;
        destination.SetLength(0);
        return false;
    }

    private sealed record BlockRange(int First, int End, long Offset, int Length);

    private static IEnumerable<BlockRange> MissingRanges(IReadOnlyList<UpdateBlock> blocks, int index,
        long offset, Dictionary<UpdateBlock, long>? local)
    {
        while (index < blocks.Count)
        {
            if (local?.ContainsKey(blocks[index]) == true)
            {
                offset += blocks[index++].Size;
                continue;
            }
            int first = index, length = 0;
            while (index < blocks.Count && length + blocks[index].Size <= MaximumRangeSize &&
                local?.ContainsKey(blocks[index]) != true)
                length += blocks[index++].Size;
            yield return new(first, index, offset, length);
            offset += length;
        }
    }

    private async Task<bool> TryDownloadBlocksAsync(UpdatePackage package, Stream destination, string? baseExecutable,
        DownloadSession session, CancellationToken cancellationToken)
    {
        if (package.Manifest is not { } asset || asset.Size is <= 0 or > UpdateBlockManifest.MaximumManifestSize ||
            !UpdatePackage.ValidDigest(asset.Sha256)) return false;
        var manifest = await TryReadManifestAsync(package, asset, session, cancellationToken).ConfigureAwait(false);
        if (manifest is null) return false;

        using var baseFile = baseExecutable is null ? null : TryOpenBaseExecutable(baseExecutable);
        var offsets = baseFile is null ? null : ScanBaseExecutable(baseFile, cancellationToken);
        var buffer = new byte[UpdateBlockManifest.MaximumBlockSize];
        var blocks = manifest.Blocks;
        int index = await VerifyStagedPrefixAsync(destination, blocks, buffer, cancellationToken).ConfigureAwait(false);
        var plan = MissingRanges(blocks, index, destination.Length, offsets).ToArray();
        long bytes = plan.Sum(r => (long)r.Length);
        session.Meter.Plan(bytes, bytes < package.Size - destination.Length, Percent(destination.Length, package.Size));

        // The window includes completed ranges waiting on an earlier one. Only the
        // single ordered consumer writes to disk, so every saved prefix is resumable.
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var pending = new Queue<(ChannelReader<byte[]> Reader, Task<bool> Fetch)>();
        int next = 0;
        try
        {
            while (index < blocks.Count)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var block = blocks[index];
                if (baseFile != null && offsets != null && offsets.TryGetValue(block, out long offset))
                {
                    Memory<byte> data = buffer.AsMemory(0, block.Size);
                    if (!await TryReadBaseBlockAsync(baseFile, offset, block, data, cancellationToken).ConfigureAwait(false))
                        return false;
                    await destination.WriteAsync(data, cancellationToken).ConfigureAwait(false);
                    index++;
                    session.Meter.Staged(Percent(destination.Length, package.Size));
                    continue;
                }

                while (pending.Count < ParallelRanges && next < plan.Length)
                {
                    var range = plan[next++];
                    var pipe = Channel.CreateBounded<byte[]>(range.End - range.First);
                    pending.Enqueue((pipe.Reader, FetchRangeAsync(package, range, blocks, pipe.Writer, session, stop.Token)));
                }

                var current = pending.Peek();
                await foreach (var chunk in current.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await destination.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
                    index++;
                    session.Meter.Staged(Percent(destination.Length, package.Size));
                }
                pending.Dequeue();
                if (!await current.Fetch.ConfigureAwait(false)) return false;
            }
            return true;
        }
        finally
        {
            stop.Cancel();
            try { await Task.WhenAll(pending.Select(item => item.Fetch)).ConfigureAwait(false); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }
    }

    private async Task<UpdateBlockManifest?> TryReadManifestAsync(UpdatePackage package, UpdateManifestAsset asset,
        DownloadSession session, CancellationToken cancellationToken)
    {
        Uri address = DownloadAddress(package.Tag, ManifestAssetName);
        while (true)
        {
            HttpResponseMessage? response = null;
            try
            {
                response = await session.Transport.OpenAsync(address, null, cancellationToken).ConfigureAwait(false);
                if (response.StatusCode != HttpStatusCode.OK)
                    throw new InvalidDataException("更新清单响应不完整。");
                ValidateContentHeaders(response.Content, asset.Size);
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                idle.CancelAfter(readIdleTimeout);
                using var source = await ReadDownloadStreamAsync(response.Content, idle.Token, cancellationToken).ConfigureAwait(false);
                byte[] json = new byte[(int)asset.Size];
                await ReadTransferExactlyAsync(source, json, idle, cancellationToken, new ResponseTraffic(session, manifest: true))
                    .ConfigureAwait(false);
                await VerifyTransferEndAsync(response.Content, source, idle, cancellationToken).ConfigureAwait(false);
                if (MatchesHash(json, asset.Sha256)) return UpdateBlockManifest.TryRead(json, package);
                if (!session.Transport.ReportFailure(address, response)) return null;
            }
            catch (HttpRequestException error)
            {
                if (response != null && session.Transport.ReportFailure(address, response)) continue;
                response?.Dispose();
                response = null;
                if (!await session.RetryAsync(error, cancellationToken).ConfigureAwait(false)) return null;
            }
            catch (InvalidDataException)
            {
                if (response == null || !session.Transport.ReportFailure(address, response)) return null;
            }
            finally { response?.Dispose(); }
        }
    }

    private static FileStream? TryOpenBaseExecutable(string path)
    {
        try { return File.OpenRead(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private static Dictionary<UpdateBlock, long>? ScanBaseExecutable(FileStream baseFile, CancellationToken cancellationToken)
    {
        try
        {
            if (baseFile.Length is <= 0 or > UpdatePackage.MaximumSize) return null;
            var offsets = new Dictionary<UpdateBlock, long>(BlockComparer.Instance);
            long offset = 0;
            foreach (var block in UpdateBlockManifest.Scan(baseFile, cancellationToken))
            {
                offsets.TryAdd(block, offset);
                offset += block.Size;
            }
            return offsets;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException) { return null; }
    }

    private static async Task<int> VerifyStagedPrefixAsync(Stream destination, IReadOnlyList<UpdateBlock> blocks,
        byte[] buffer, CancellationToken cancellationToken)
    {
        destination.Position = 0;
        long verified = 0;
        int index = 0;
        while (index < blocks.Count && blocks[index].Size <= destination.Length - verified)
        {
            var block = blocks[index];
            Memory<byte> data = buffer.AsMemory(0, block.Size);
            await destination.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            if (!MatchesHash(data.Span, block.Sha256)) break;
            verified += block.Size;
            index++;
        }
        if (destination.Length != verified) destination.SetLength(verified);
        destination.Position = verified;
        return index;
    }

    private static async Task<bool> TryReadBaseBlockAsync(FileStream baseFile, long offset, UpdateBlock block,
        Memory<byte> data, CancellationToken cancellationToken)
    {
        try
        {
            baseFile.Position = offset;
            await baseFile.ReadExactlyAsync(data, cancellationToken).ConfigureAwait(false);
            return MatchesHash(data.Span, block.Sha256);
        }
        catch (IOException) { return false; }
    }

    private async Task<bool> FetchRangeAsync(UpdatePackage package, BlockRange range,
        IReadOnlyList<UpdateBlock> blocks, ChannelWriter<byte[]> output, DownloadSession session, CancellationToken token)
    {
        var address = DownloadAddress(package.Tag);
        long start = range.Offset, limit = start + range.Length;
        int index = range.First;
        try
        {
            while (start < limit)
            {
                token.ThrowIfCancellationRequested();
                HttpResponseMessage? response = null;
                try
                {
                    response = await session.Transport.OpenAsync(address, new RangeHeaderValue(start, limit - 1), token)
                        .ConfigureAwait(false);
                    if (response.StatusCode != HttpStatusCode.PartialContent ||
                        DownloadRange(response, start, package.Size) is not { } actual || actual != (start, limit))
                        throw new InvalidDataException("服务器未返回所请求的更新区间。");
                    ValidateContentHeaders(response.Content, limit - start);
                    using var idle = CancellationTokenSource.CreateLinkedTokenSource(token);
                    idle.CancelAfter(readIdleTimeout);
                    using var source = await ReadDownloadStreamAsync(response.Content, idle.Token, token).ConfigureAwait(false);
                    var traffic = new ResponseTraffic(session);
                    while (index < range.End)
                    {
                        var block = blocks[index];
                        byte[] data = new byte[block.Size];
                        await ReadTransferExactlyAsync(source, data, idle, token, traffic).ConfigureAwait(false);
                        if (!MatchesHash(data, block.Sha256))
                            throw new InvalidDataException("更新区间校验失败。");
                        if (index + 1 == range.End)
                            await VerifyTransferEndAsync(response.Content, source, idle, token).ConfigureAwait(false);
                        await output.WriteAsync(data, token).ConfigureAwait(false);
                        start += block.Size;
                        index++;
                    }
                }
                catch (HttpRequestException error)
                {
                    if (response != null && session.Transport.ReportFailure(address, response)) continue;
                    response?.Dispose();
                    response = null;
                    if (!await session.RetryAsync(error, token).ConfigureAwait(false)) return false;
                }
                catch (InvalidDataException)
                {
                    if (response == null || !session.Transport.ReportFailure(address, response)) return false;
                }
                finally { response?.Dispose(); }
            }
            return true;
        }
        finally { output.TryComplete(); }
    }

    private static bool MatchesHash(ReadOnlySpan<byte> data, string digest) =>
        string.Equals(Convert.ToHexString(SHA256.HashData(data)), digest, StringComparison.OrdinalIgnoreCase);

    private static (long Start, long End)? DownloadRange(HttpResponseMessage response, long offset, long size)
    {
        if (response.StatusCode == HttpStatusCode.OK) return (0, size);
        if (response.StatusCode == HttpStatusCode.PartialContent &&
            response.Content.Headers.ContentRange is { Unit: var unit, From: long from, To: long to, Length: long total } &&
            string.Equals(unit, "bytes", StringComparison.OrdinalIgnoreCase) &&
            from == offset && to >= from && to < total && total == size)
            return (from, to + 1);
        if (offset > 0 && response.StatusCode is HttpStatusCode.PartialContent or HttpStatusCode.RequestedRangeNotSatisfiable)
            return null;
        throw new InvalidDataException("GitHub 返回了无法验证的更新数据范围。");
    }

    private async Task CopyRangeAsync(HttpContent content, Stream destination, (long Start, long End) range,
        long size, DownloadSession session, CancellationToken cancellationToken)
    {
        ValidateContentHeaders(content, range.End - range.Start);

        if (range.Start == 0 && destination.Length != 0) destination.SetLength(0);
        destination.Position = range.Start;
        long copied = range.Start;
        var traffic = new ResponseTraffic(session);

        var buffer = new byte[128 * 1024];
        using var idle = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        idle.CancelAfter(readIdleTimeout);
        using var source = await ReadDownloadStreamAsync(content, idle.Token, cancellationToken).ConfigureAwait(false);
        while (copied < range.End)
        {
            int read = await ReadTransferAsync(source, buffer, idle, cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new HttpRequestException("更新下载提前结束。");
            if (read > range.End - copied) throw new InvalidDataException("更新包大小超出发行记录。");
            traffic.Receive(read);
            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            copied += read;
            session.Meter.Staged(Percent(copied, size));
        }
        if (destination.Length != range.End) throw new IOException("无法保存已下载的更新数据。");
    }

    private static void ValidateContentHeaders(HttpContent content, long size)
    {
        if (content.Headers.ContentEncoding.Any(value => !string.Equals(value, "identity", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("GitHub 返回了意外的更新包编码。");
        if (content.Headers.ContentLength is long length && length != size)
            throw new InvalidDataException("更新包大小与发行记录不符。");
    }

    // Slow but non-idle responses should only be interrupted when another route exists.
    private sealed class ResponseTraffic(DownloadSession session, bool manifest = false)
    {
        private long since = Environment.TickCount64;
        private long received;

        public void Receive(int bytes)
        {
            if (!manifest) session.Meter.Receive(bytes);
            if (!session.Transport.HasAlternate) return;
            received += bytes;
            long now = Environment.TickCount64;
            if (now - since < 8000) return;
            if (received * 1000 < 16 * 1024 * (now - since))
                throw new HttpRequestException("更新线路持续低速，正在切换。");
            since = now;
            received = 0;
        }
    }

    private async Task ReadTransferExactlyAsync(Stream source, Memory<byte> buffer, CancellationTokenSource idle,
        CancellationToken cancellationToken, ResponseTraffic traffic)
    {
        while (!buffer.IsEmpty)
        {
            int read = await ReadTransferAsync(source, buffer, idle, cancellationToken).ConfigureAwait(false);
            if (read == 0) throw new HttpRequestException("更新下载提前结束。");
            traffic.Receive(read);
            buffer = buffer[read..];
        }
    }

    private async Task VerifyTransferEndAsync(HttpContent content, Stream source, CancellationTokenSource idle,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength is null &&
            await ReadTransferAsync(source, new byte[1], idle, cancellationToken).ConfigureAwait(false) != 0)
            throw new InvalidDataException("更新包大小超出发行记录。");
    }

    private async Task<int> ReadTransferAsync(Stream source, Memory<byte> buffer, CancellationTokenSource idle,
        CancellationToken cancellationToken)
    {
        idle.CancelAfter(readIdleTimeout);
        try { return await source.ReadAsync(buffer, idle.Token).ConfigureAwait(false); }
        catch (IOException error) { throw new HttpRequestException("连接在下载时中断。", error); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new HttpRequestException("下载长时间未收到数据。", error); }
        finally { idle.CancelAfter(Timeout.InfiniteTimeSpan); }
    }

    private static async Task<Stream> ReadDownloadStreamAsync(HttpContent content, CancellationToken idle,
        CancellationToken cancellationToken)
    {
        try { return await content.ReadAsStreamAsync(idle).ConfigureAwait(false); }
        catch (IOException error) { throw new HttpRequestException("无法读取更新下载。", error); }
        catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
        { throw new HttpRequestException("下载长时间未收到数据。", error); }
    }

    private static bool Retryable(HttpStatusCode? status) =>
        status is null or HttpStatusCode.RequestTimeout || (int)status.Value >= 500;

    private static int Percent(long length, long size) => (int)(length * 100 / size);

    private static Uri DownloadAddress(string tag, string name = AssetName) =>
        new($"{RepositoryUrl}/releases/download/{Uri.EscapeDataString(tag)}/{name}");

    private static string? StringProperty(JsonElement item, string name) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static bool BooleanProperty(JsonElement item, string name, bool expected) =>
        item.ValueKind == JsonValueKind.Object && item.TryGetProperty(name, out var value) &&
        value.ValueKind == (expected ? JsonValueKind.True : JsonValueKind.False);

    public void Dispose() => client.Dispose();
}
