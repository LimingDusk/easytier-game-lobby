using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using GameLobby;

internal static class UpdateWindowsChecks
{
    internal static Lobby CreatePreviewLobby()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var installation = new UpdateInstallation(programFiles, Environment.ProcessPath!, Parse("0.2.0-alpha.8"));
        const string tag = "v0.2.0-alpha.9";
        var releases = new[]
        {
            new
            {
                tag_name = tag, prerelease = true, draft = false,
                assets = new[]
                {
                    new
                    {
                        name = GitHubUpdates.AssetName, state = "uploaded", size = 12,
                        digest = "sha256:" + new string('A', 64),
                        browser_download_url = $"{GitHubUpdates.RepositoryUrl}/releases/download/{tag}/{GitHubUpdates.AssetName}"
                    }
                }
            }
        };
        return new Lobby(installation, new GitHubUpdates(new Reply(_ =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(releases)) })));
    }

    internal static void Run(string fixture)
    {
        if (UpdateRestart.SkipRedirect([], false) || !UpdateRestart.SkipRedirect([], true) ||
            !UpdateRestart.SkipRedirect(["--no-redirect"], false) ||
            UpdateRestart.SkipRedirect(["--no-redirect", "unexpected"], false))
            throw new InvalidOperationException("A recovery launch should skip redirection only when requested.");

        string path = Path.GetFullPath(fixture);
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string sandbox = Path.Combine(programFiles, "EasyTierGameLobbyUpdateChecks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sandbox);
        try
        {
            string original = Path.Combine(sandbox, "Original.exe");
            File.WriteAllText(original, "original");
            var installation = new UpdateInstallation(sandbox, original, Parse("0.0.0-alpha.1"));
            string tag = "v" + FileVersionInfo.GetVersionInfo(path).ProductVersion;
            using (var corrupt = new GitHubUpdates(new Reply(_ =>
                new(HttpStatusCode.OK) { Content = new ByteArrayContent([0, 1, 2]) })))
            {
                bool rejected = false;
                try
                {
                    installation.ApplyAsync(corrupt, new(tag, 3, new string('A', 64)), null, CancellationToken.None)
                        .GetAwaiter().GetResult();
                }
                catch (InvalidDataException) { rejected = true; }
                if (!rejected || installation.TryLaunchInstalledUpdate() is not null)
                    throw new InvalidOperationException("A damaged update must not activate a version.");
            }

            UpdatePackage package;
            using (var source = File.OpenRead(path))
                package = new(tag, source.Length, Convert.ToHexString(SHA256.HashData(source)));

            string installedCache = LauncherCache(sandbox, original);
            string receipt = Path.Combine(installedCache, "installed.json");
            using (var record = UpdateFiles.CreateFile(receipt, FileMode.CreateNew))
                JsonSerializer.Serialize(record, new UpdatePackage("v2147483647.0.0", 1, new string('B', 64)));
            CheckConfirmedTarget(installation, package, newerInstalled: false);
            File.Delete(receipt);

            string abandoned = CacheFile(installedCache, 1, "package.download");
            using var pause = new CancellationTokenSource();
            using (var first = new GitHubUpdates(new Reply(_ =>
                new(HttpStatusCode.OK) { Content = new StreamContent(File.OpenRead(path)) })))
            {
                try
                {
                    installation.ApplyAsync(first, package, new InlineProgress(update =>
                    {
                        if (update is { Phase: UpdatePhase.Downloading, Percent: > 0 and < 100 }) pause.Cancel();
                    }), pause.Token).GetAwaiter().GetResult();
                    throw new InvalidOperationException("The partial download should be paused before activation.");
                }
                catch (OperationCanceledException) when (pause.IsCancellationRequested) { }
            }
            if (installation.TryLaunchInstalledUpdate() is not null)
                throw new InvalidOperationException("A paused download must not activate a version.");
            if (!File.Exists(abandoned))
                throw new InvalidOperationException("Pausing an update should not trim the cache.");

            using var valid = new GitHubUpdates(new Reply(request =>
            {
                long offset = request.Headers.Range?.Ranges.Single().From ?? 0;
                if (offset <= 0 || offset >= package.Size)
                    throw new InvalidOperationException("The protected download was not resumed.");
                var file = File.OpenRead(path);
                file.Position = offset;
                var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new StreamContent(file) };
                response.Content.Headers.ContentRange = new ContentRangeHeaderValue(offset, package.Size - 1, package.Size);
                return response;
            }));
            string obsolete = CacheFile(installedCache, 2, GitHubUpdates.AssetName);
            string unrelated = CacheFile(installedCache, 2, "unrelated.txt");
            string recent = CacheFile(installedCache, 3, "package.download", old: false);
            string busy = CacheFile(installedCache, 4, GitHubUpdates.AssetName);
            string previous = CacheFile(installedCache, 5, GitHubUpdates.AssetName);
            string sibling = LauncherCache(sandbox, Path.Combine(sandbox, "Other.exe"));
            UpdateFiles.DirectoryAt(sibling, create: true);
            string otherLauncher = CacheFile(sibling, 6, "package.download");
            string current = CacheFile(installedCache, 7, GitHubUpdates.AssetName);
            var reopened = new UpdateInstallation(sandbox, current, Parse("0.0.0-alpha.1"));
            string previousDigest = Path.GetFileName(Path.GetDirectoryName(previous)!);
            using (var record = UpdateFiles.CreateFile(Path.Combine(installedCache, "installed.json"), FileMode.CreateNew))
                JsonSerializer.Serialize(record, new UpdatePackage("v0.0.0-alpha.1", 1, previousDigest));
            using (File.Open(busy, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete))
            {
                int pid = reopened.ApplyAsync(valid, package, null, CancellationToken.None)
                    .GetAwaiter().GetResult();
                using var child = Process.GetProcessById(pid);
                VerifyAndClose(child);
            }
            if (File.Exists(obsolete) || Directory.Exists(Path.GetDirectoryName(abandoned)) ||
                !new[] { current, previous, unrelated, recent, busy, otherLauncher }.All(File.Exists))
                throw new InvalidOperationException("Update cleanup must remove only expired, unused files of this launcher.");

            using var relaunched = installation.TryLaunchInstalledUpdate()
                ?? throw new InvalidOperationException("The original launcher did not open the installed version.");
            string installedPath = Path.Combine(installedCache, package.Sha256, GitHubUpdates.AssetName);
            VerifyAndClose(relaunched, installedPath);
            using (var record = JsonDocument.Parse(File.ReadAllText(Path.Combine(installedCache, "installed.json"))))
                if (!record.RootElement.EnumerateObject().Select(property => property.Name).ToHashSet().SetEquals(["Tag", "Size", "Sha256"]))
                    throw new InvalidOperationException("The launcher receipt changed its legacy schema.");
            CheckConfirmedTarget(installation, new UpdatePackage("v0.0.0-alpha.2", 1, new string('C', 64)), newerInstalled: true);
            CheckAlternateLauncher(sandbox, original, path, package, installedPath);
            if (File.ReadAllText(original) != "original")
                throw new InvalidOperationException("The original launcher was modified.");
            Console.WriteLine("Protected Windows installation, resume, cache cleanup, failed checksum and relaunch across launcher locations passed.");
        }
        finally { Directory.Delete(sandbox, recursive: true); }
    }

    // An old launcher's offer can race another instance's completed installation.
    // A stale receipt must never change the URL, even on the second attempt.
    private static void CheckConfirmedTarget(UpdateInstallation installation, UpdatePackage confirmed, bool newerInstalled)
    {
        int requests = 0;
        using var offline = new GitHubUpdates(new Reply(request =>
        {
            requests++;
            if (request.RequestUri?.AbsoluteUri !=
                $"{GitHubUpdates.RepositoryUrl}/releases/download/{Uri.EscapeDataString(confirmed.Tag)}/{GitHubUpdates.AssetName}")
                throw new InvalidOperationException("The installed receipt changed the confirmed download target.");
            return new(HttpStatusCode.Gone);
        }));
        for (int i = 0; i < 2; i++)
        {
            try
            {
                int pid = installation.ApplyAsync(offline, confirmed, null, CancellationToken.None).GetAwaiter().GetResult();
                using var child = Process.GetProcessById(pid);
                VerifyAndClose(child);
                throw new InvalidOperationException("An unexpected update was launched.");
            }
            catch (HttpRequestException error) when (!newerInstalled && error.StatusCode == HttpStatusCode.Gone) { }
            catch (NewerUpdateInstalledException) when (newerInstalled) { }
        }
        if (requests != (newerInstalled ? 0 : 2))
            throw new InvalidOperationException("Only a verified, newer installation should prevent the confirmed download.");
    }

    private static string CacheFile(string cache, byte value, string name, bool old = true)
    {
        string folder = Path.Combine(cache, Convert.ToHexString(SHA256.HashData(new byte[] { value })));
        UpdateFiles.DirectoryAt(folder, create: true);
        string path = Path.Combine(folder, name);
        using (var file = UpdateFiles.CreateFile(path, FileMode.CreateNew)) file.WriteByte(value);
        if (old) File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(-30));
        return path;
    }

    private static void CheckAlternateLauncher(string sandbox, string original, string fixture, UpdatePackage package,
        string installedPath)
    {
        string alternate = Path.Combine(sandbox, "Moved.exe");
        File.Copy(original, alternate);
        var moved = new UpdateInstallation(sandbox, alternate, Parse("0.0.0-alpha.1"));
        using (var recovered = moved.TryLaunchInstalledUpdate() ??
            throw new InvalidOperationException("A moved launcher did not recover the installed version."))
            VerifyAndClose(recovered, installedPath);

        string alternateCache = LauncherCache(sandbox, alternate);
        string packageDirectory = Path.Combine(alternateCache, package.Sha256);
        UpdateFiles.DirectoryAt(alternateCache, create: true);
        UpdateFiles.DirectoryAt(packageDirectory, create: true);
        string alternateExecutable = Path.Combine(packageDirectory, GitHubUpdates.AssetName);
        using (var file = File.OpenRead(fixture))
        using (var copy = UpdateFiles.CreateFile(alternateExecutable, FileMode.CreateNew))
            file.CopyTo(copy);

        string alternateReceipt = Path.Combine(alternateCache, "installed.json");
        using (var receipt = UpdateFiles.CreateFile(alternateReceipt, FileMode.CreateNew))
            JsonSerializer.Serialize(receipt, package with { Tag = "v2147483647.0.0" });
        using (var recovered = moved.TryLaunchInstalledUpdate() ??
            throw new InvalidOperationException("A false product version blocked a valid older receipt."))
            VerifyAndClose(recovered, installedPath);
        CheckConfirmedTarget(moved, new UpdatePackage("v0.0.0-alpha.2", 1, new string('C', 64)), newerInstalled: false);

        File.Delete(alternateReceipt);
        using (var receipt = UpdateFiles.CreateFile(alternateReceipt, FileMode.CreateNew))
            JsonSerializer.Serialize(receipt, package);
        using (var exact = moved.TryLaunchInstalledUpdate() ??
            throw new InvalidOperationException("An exact receipt was skipped for an equal release."))
            VerifyAndClose(exact, alternateExecutable);

        var current = new UpdateInstallation(sandbox, installedPath, Parse(package.Tag));
        using var redundant = current.TryLaunchInstalledUpdate();
        if (redundant is not null)
        {
            VerifyAndClose(redundant);
            throw new InvalidOperationException("Startup tried to relaunch an already running release.");
        }
    }

    private static string LauncherCache(string sandbox, string launcher) => Path.Combine(sandbox,
        "EasyTierGameLobbyUpdates", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(launcher.ToUpperInvariant()))));

    private static void VerifyAndClose(Process child, string? expectedPath = null)
    {
        try
        {
            // Retain a process handle before asking the window to close so ExitCode stays available.
            _ = child.SafeHandle;
            if (expectedPath is not null && !string.Equals(child.MainModule?.FileName, expectedPath, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Startup selected the wrong cached executable.");
            if (child.MainWindowHandle == IntPtr.Zero || !child.CloseMainWindow() ||
                !child.WaitForExit(8000))
                throw new InvalidOperationException("The updated lobby did not open and close normally.");

            int exitCode = child.ExitCode;
            if (exitCode != 0)
                throw new InvalidOperationException($"The updated lobby exited with code 0x{exitCode:X8}.");
        }
        finally
        {
            UpdateRestart.Stop(child);
            child.WaitForExit(5000);
        }
    }

    private static ReleaseVersion Parse(string value) => ReleaseVersion.TryParse(value, out var version)
        ? version : throw new InvalidOperationException("Invalid fixture version.");

    private sealed class InlineProgress(Action<UpdateProgress> report) : IProgress<UpdateProgress>
    {
        public void Report(UpdateProgress value) => report(value);
    }

    private sealed class Reply(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(respond(request));
        }
    }
}
