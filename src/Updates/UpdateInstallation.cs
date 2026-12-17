using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace GameLobby;

internal sealed class NewerUpdateInstalledException(string tag)
    : InvalidOperationException($"已安装更高版本 {tag}，请重新打开大厅。");

internal sealed class UpdateInstallation
{
    private sealed record InstalledUpdate(string Directory, UpdatePackage Package, ReleaseVersion Version, DateTime Completed);

    private const string DownloadName = "package.download";
    private readonly string programFiles;
    private readonly string root;
    private readonly string directory;
    private readonly string executable;
    private readonly string receipt;

    internal UpdateInstallation(string programFiles, string executable, ReleaseVersion current)
    {
        this.programFiles = Path.GetFullPath(programFiles);
        root = Path.Combine(this.programFiles, "EasyTierGameLobbyUpdates");
        this.executable = Path.GetFullPath(executable);
        Current = current;

        var parts = Path.GetRelativePath(root, this.executable).Split(Path.DirectorySeparatorChar);
        string id = parts.Length == 3 && UpdatePackage.ValidDigest(parts[0]) && UpdatePackage.ValidDigest(parts[1]) &&
            string.Equals(parts[2], GitHubUpdates.AssetName, StringComparison.OrdinalIgnoreCase)
            ? parts[0]
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(this.executable.ToUpperInvariant())));
        directory = Path.Combine(root, id);
        receipt = Path.Combine(directory, "installed.json");
    }

    internal ReleaseVersion Current { get; }

    internal static UpdateInstallation? ForRelease()
    {
        string programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (programFiles.Length == 0 || Environment.ProcessPath is not { } executable ||
            typeof(UpdateInstallation).Assembly.GetManifestResourceInfo("GameLobby.EasyTier.zip") is null ||
            !ReleaseVersion.TryParse(SessionLog.Version, out var installed))
            return null;
        return new(programFiles, executable, installed);
    }

    internal Process? TryLaunchInstalledUpdate()
    {
        try
        {
            if (!Directory.Exists(root)) return null;
            EnsureRoot(create: false);
            var candidates = Directory.EnumerateDirectories(root)
                .Where(path => UpdatePackage.ValidDigest(Path.GetFileName(path)))
                .Select(ReadInstalledUpdate)
                .OfType<InstalledUpdate>()
                .OrderByDescending(update => update.Version)
                .ThenByDescending(update => string.Equals(update.Directory, directory, StringComparison.OrdinalIgnoreCase))
                .ThenByDescending(update => update.Completed);
            foreach (var update in candidates)
            {
                try { return LaunchVerified(update.Directory, update.Package); }
                catch (Exception error) when (IsStartupUpdateFailure(error)) { }
            }
        }
        catch (Exception error) when (IsStartupUpdateFailure(error)) { }
        return null;
    }

    private InstalledUpdate? ReadInstalledUpdate(string path)
    {
        try
        {
            UpdateFiles.DirectoryAt(path, create: false);
            string completedReceipt = Path.Combine(path, "installed.json");
            if (ReadReceipt(completedReceipt) is not { } package) return null;
            var version = GetVersion(package);
            if (!IsNewer(version) || string.Equals(PackagePath(path, package), executable, StringComparison.OrdinalIgnoreCase))
                return null;
            return new(path, package, version, File.GetLastWriteTimeUtc(completedReceipt));
        }
        catch (Exception error) when (IsStartupUpdateFailure(error)) { return null; }
    }

    private static bool IsStartupUpdateFailure(Exception error) => error is IOException or InvalidDataException or
        UnauthorizedAccessException or Win32Exception or InvalidOperationException;

    internal async Task<int> ApplyAsync(GitHubUpdates source, UpdatePackage package, IProgress<UpdateProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (!package.IsValid() || !IsNewer(GetVersion(package)))
            throw new InvalidDataException("更新包版本无效。");
        EnsureRoot(create: true);
        UpdateFiles.DirectoryAt(directory, create: true);
        using var updateLock = UpdateFiles.CreateFile(Path.Combine(directory, "update.lock"), FileMode.OpenOrCreate);
        cancellationToken.ThrowIfCancellationRequested();
        var installed = ReadReceipt(receipt);
        // A receipt may outlive its executable. It can prevent a downgrade, but it
        // must never substitute a different download for the one the user approved.
        if (installed is not null && IsNewer(GetVersion(installed)) &&
            GetVersion(installed).CompareTo(GetVersion(package)) > 0 && IsInstalled(installed))
            throw new NewerUpdateInstalledException(installed.Tag);

        string executablePath = PackagePath(directory, package);
        string packageDirectory = Path.GetDirectoryName(executablePath)!;
        UpdateFiles.DirectoryAt(packageDirectory, create: true);
        string download = Path.Combine(packageDirectory, DownloadName);
        string pending = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".json");
        try
        {
            if (!IsCached(executablePath, package))
            {
                try
                {
                    using var file = UpdateFiles.CreateFile(download, FileMode.OpenOrCreate);
                    await source.DownloadAsync(package, file, progress, cancellationToken, executable).ConfigureAwait(false);
                    file.Flush(flushToDisk: true);
                }
                catch (InvalidDataException) { TryDelete(download); throw; }
                File.Move(download, executablePath, overwrite: true);
            }

            using (var record = UpdateFiles.CreateFile(pending, FileMode.CreateNew))
            {
                JsonSerializer.Serialize(record, new { package.Tag, package.Size, package.Sha256 });
                record.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Report(new(UpdatePhase.Starting));
            using var child = LaunchVerified(directory, package, cancellationToken);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                File.Move(pending, receipt, overwrite: true);
            }
            catch { UpdateRestart.Stop(child); throw; }
            TrimOldPackages(package, installed);
            return child.Id;
        }
        finally { TryDelete(pending); }
    }

    // Only after activation, while this launcher's update.lock is still held.
    private void TrimOldPackages(UpdatePackage active, UpdatePackage? previous)
    {
        var cutoff = DateTime.UtcNow.AddDays(-7);
        string? runningFolder = Path.GetDirectoryName(executable);
        string[] files = [GitHubUpdates.AssetName, DownloadName];
        try
        {
            foreach (string folder in Directory.EnumerateDirectories(directory))
            {
                string digest = Path.GetFileName(folder);
                if (!UpdatePackage.ValidDigest(digest) ||
                    digest.Equals(active.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    digest.Equals(previous?.Sha256, StringComparison.OrdinalIgnoreCase) ||
                    folder.Equals(runningFolder, StringComparison.OrdinalIgnoreCase))
                    continue;

                try
                {
                    UpdateFiles.DirectoryAt(folder, create: false);
                    bool removed = false;
                    foreach (string name in files)
                    {
                        string path = Path.Combine(folder, name);
                        if (!File.Exists(path)) continue;
                        UpdateFiles.VerifyFile(path);
                        if (File.GetLastWriteTimeUtc(path) >= cutoff) continue;
                        // Delete only if the same open can also obtain exclusive access.
                        using var unused = File.OpenHandle(path, FileMode.Open, FileAccess.Read,
                            FileShare.None, FileOptions.DeleteOnClose);
                        removed = true;
                    }
                    if (removed && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
                }
                catch (Exception error) when (IsCleanupFailure(error)) { /* Busy or untrusted package. */ }
            }
        }
        catch (Exception error) when (IsCleanupFailure(error)) { /* Cleanup cannot undo a successful update. */ }
    }

    private static bool IsCleanupFailure(Exception error) =>
        IsStartupUpdateFailure(error) || error is ArgumentException or System.Security.SecurityException;

    private void EnsureRoot(bool create)
    {
        for (var ancestor = new DirectoryInfo(programFiles); ancestor != null; ancestor = ancestor.Parent)
            if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Program Files 路径使用了重解析点。");
        UpdateFiles.DirectoryAt(root, create);
    }

    private static UpdatePackage? ReadReceipt(string path)
    {
        if (!File.Exists(path)) return null;
        UpdateFiles.VerifyFile(path);
        using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        if (file.Length > 4096) return null;
        try
        {
            var package = JsonSerializer.Deserialize<UpdatePackage>(file);
            return package?.IsValid() == true ? package : null;
        }
        catch (JsonException) { return null; }
    }

    private bool IsInstalled(UpdatePackage package)
    {
        try
        {
            using var file = OpenVerified(directory, package);
            return true;
        }
        // Busy files and ACL failures are not proof that the newer version is gone.
        catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException or InvalidDataException)
        {
            return false;
        }
    }

    private static FileStream OpenVerified(string installDirectory, UpdatePackage package)
    {
        string path = PackagePath(installDirectory, package);
        string folder = Path.GetDirectoryName(path)!;
        UpdateFiles.DirectoryAt(folder, create: false);
        UpdateFiles.VerifyFile(path);
        var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            if (!Matches(file, package) ||
                !ReleaseVersion.TryParse(FileVersionInfo.GetVersionInfo(path).ProductVersion, out var product) ||
                product.CompareTo(GetVersion(package)) != 0)
                throw new InvalidDataException("更新程序的版本或 SHA-256 校验失败。");
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private Process LaunchVerified(string installDirectory, UpdatePackage package, CancellationToken cancellationToken = default)
    {
        using var file = OpenVerified(installDirectory, package);
        // The .NET host adds the app name and bundle ID to its extraction path.
        string extraction = Path.Combine(root, "runtime");
        UpdateFiles.DirectoryAt(extraction, create: true);
        return UpdateRestart.Launch(file.Name, extraction, cancellationToken);
    }

    private static bool IsCached(string path, UpdatePackage package)
    {
        if (!File.Exists(path)) return false;
        UpdateFiles.VerifyFile(path);
        using var file = File.OpenRead(path);
        return Matches(file, package);
    }

    private static bool Matches(Stream file, UpdatePackage package) => file.Length == package.Size &&
        string.Equals(Convert.ToHexString(SHA256.HashData(file)), package.Sha256, StringComparison.OrdinalIgnoreCase);

    private static ReleaseVersion GetVersion(UpdatePackage package) =>
        ReleaseVersion.TryParse(package.Tag, out var version) ? version :
        throw new InvalidDataException("更新包版本无效。");

    private bool IsNewer(ReleaseVersion version) =>
        version.CompareTo(Current) > 0 && (Current.IsPrerelease || !version.IsPrerelease);

    private static string PackagePath(string installDirectory, UpdatePackage package) =>
        Path.Combine(installDirectory, package.Sha256.ToUpperInvariant(), GitHubUpdates.AssetName);

    private static void TryDelete(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}
