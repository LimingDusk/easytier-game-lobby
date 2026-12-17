using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Security.Cryptography;

namespace GameLobby;

internal static class EngineBundle
{
    private const string Resource = "GameLobby.EasyTier.zip";
    private static readonly Assembly Bundle = typeof(EngineBundle).Assembly;
    // The pinned Windows archive also includes two unrelated web servers.
    private static readonly string[] RuntimeFiles =
        ["easytier-core.exe", "easytier-cli.exe", "WinDivert64.sys", "Packet.dll", "wintun.dll"];

    public static string Locate() => Bundle.GetManifestResourceInfo(Resource) is null
        ? Path.Combine(AppContext.BaseDirectory, "engine") // Developer build.
        : LocateBundled(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles));

    internal static string LocateBundled(string cacheRoot)
    {
        using var payload = Bundle.GetManifestResourceStream(Resource) ??
            throw new InvalidDataException("未找到内嵌 EasyTier 压缩包。");
        string? expected = Bundle.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(entry => entry.Key == "EngineArchiveSha256")?.Value;
        return Install(payload, expected, cacheRoot);
    }

    internal static string VerifyArchive(Stream payload, string? expected)
    {
        string actual = Convert.ToHexString(SHA256.HashData(payload));
        if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("内嵌 EasyTier 压缩包未通过 SHA-256 校验，请重新下载联机大厅。");
        payload.Position = 0;
        return actual;
    }

    internal static string Install(Stream payload, string? expected, string cacheRoot)
    {
        string digest = VerifyArchive(payload, expected);
        using var zip = new ZipArchive(payload, ZipArchiveMode.Read, leaveOpen: true);
        var files = RuntimeFiles.Select(name =>
        {
            var entry = zip.Entries.SingleOrDefault(item => item.Name == name);
            if (entry == null || entry.Length == 0)
                throw new InvalidDataException($"内嵌 EasyTier 压缩包缺少 {name}。");
            using var source = entry.Open();
            return (Entry: entry, Hash: SHA256.HashData(source));
        }).ToArray();

        if (!Path.IsPathFullyQualified(cacheRoot)) throw new IOException("无法确定 EasyTier 安装目录。");
        RejectLinks(new DirectoryInfo(cacheRoot));
        string root = Path.Combine(cacheRoot, "EasyTierGameLobbyEngines");
        DirectoryAt(root, create: true);

        bool IsIntact(string folder)
        {
            try
            {
                DirectoryAt(folder, create: false);
                // The engine can also create state or log files in its working directory.
                foreach (string path in Directory.EnumerateFileSystemEntries(folder))
                    if (Path.GetExtension(path).ToLowerInvariant() is ".dll" or ".exe" or ".sys" &&
                        !RuntimeFiles.Contains(Path.GetFileName(path), StringComparer.OrdinalIgnoreCase))
                        return false;
                foreach (var (entry, hash) in files)
                {
                    string path = Path.Combine(folder, entry.Name);
#if WINDOWS
                    UpdateFiles.VerifyFile(path);
#else
                    if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return false;
#endif
                    using var file = File.OpenRead(path);
                    if (file.Length != entry.Length || !SHA256.HashData(file).AsSpan().SequenceEqual(hash)) return false;
                }
                return true;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
        }

        // Never edit or delete an existing generation. Another lobby may still be using it.
        string prefix = digest + "-";
        string Generation(int number) => Path.Combine(root, prefix + number.ToString(CultureInfo.InvariantCulture));
        int current = Directory.EnumerateFileSystemEntries(root, prefix + "*")
            .Select(path => int.TryParse(Path.GetFileName(path).AsSpan(prefix.Length), NumberStyles.None,
                CultureInfo.InvariantCulture, out int number) ? number : -1)
            .DefaultIfEmpty(-1).Max();
        if (current >= 0 && IsIntact(Generation(current))) return Generation(current);

        string target = Generation(checked(current + 1));
        string stage = Path.Combine(root, Guid.NewGuid().ToString("N"));
        DirectoryAt(stage, create: true);
        try
        {
            foreach (var (entry, _) in files)
            {
                string path = Path.Combine(stage, entry.Name);
                using var source = entry.Open();
#if WINDOWS
                using var output = UpdateFiles.CreateFile(path, FileMode.CreateNew);
#else
                using var output = File.Open(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
#endif
                source.CopyTo(output);
            }
            if (!IsIntact(stage)) throw new InvalidDataException("EasyTier 内核解压后校验失败。");
            try { Directory.Move(stage, target); }
            catch (Exception e) when ((e is IOException or UnauthorizedAccessException) && IsIntact(target))
            {
                // Another launcher finished first. Only reuse its verified copy.
            }
            return target;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    private static void RejectLinks(DirectoryInfo directory)
    {
        if (OperatingSystem.IsWindows() && directory.Parent != null) RejectLinks(directory.Parent);
        if ((directory.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("EasyTier 安装目录使用了重解析点。");
    }

    private static void DirectoryAt(string path, bool create)
    {
#if WINDOWS
        UpdateFiles.DirectoryAt(path, create);
#else
        // Portable integrity checks run without Windows ACLs.
        if (create) Directory.CreateDirectory(path);
        RejectLinks(new DirectoryInfo(path));
#endif
    }
}
