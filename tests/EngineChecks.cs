using System.IO.Compression;
using System.Security.Cryptography;
using GameLobby;

internal static class EngineChecks
{
    private const string Core = "easytier-core.exe", Cli = "easytier-cli.exe";
    private static readonly string[] Tools = [Core, Cli, "WinDivert64.sys", "Packet.dll", "wintun.dll"];

    public static void Run()
    {
        var folder = Directory.CreateTempSubdirectory("GameLobby-engines-");
        try
        {
            byte[] archive = Package(Tools);
            string Install() => Load(archive, folder.FullName);
            string ConcurrentInstall()
            {
                var paths = new string[8];
                Parallel.For(0, paths.Length, i => paths[i] = Install());
                if (paths.Distinct().Count() != 1)
                    throw new Exception("Concurrent repairs must agree on one complete engine.");
                foreach (string tool in Tools)
                    if (File.ReadAllText(Path.Combine(paths[0], tool)) != tool)
                        throw new Exception("The restored engine has an incomplete runtime.");
                return paths[0];
            }

            string original = ConcurrentInstall();
            if (Install() != original) throw new Exception("A healthy engine should be reused.");
            Reject(() => Load(archive, folder.FullName, new string('0', 64)));
            Reject(() => Load(Package(Tools.Except([Cli])), folder.FullName));

            string originalCore = Path.Combine(original, Core);
            File.WriteAllText(originalCore, new string('x', Core.Length));
            string repaired = ConcurrentInstall();
            if (original == repaired || File.ReadAllText(originalCore) != new string('x', Core.Length))
                throw new Exception("Same-size engine corruption should be repaired without replacing an existing directory.");

            string unrelated = Path.Combine(repaired, "personal.txt");
            File.WriteAllText(unrelated, "leave me alone");
            if (Install() != repaired) throw new Exception("Runtime data should not invalidate a healthy engine.");
            File.Delete(Path.Combine(repaired, Cli));
            string complete = ConcurrentInstall();
            if (File.ReadAllText(unrelated) != "leave me alone" || complete == repaired)
                throw new Exception("Repair must preserve unrelated files in the previous directory.");
            File.WriteAllBytes(Path.Combine(complete, "wintun.dll"), []);
            string final = ConcurrentInstall();
            if (complete == final || Install() != final)
                throw new Exception("Repair must include dependencies and persist across launches.");
            string extra = Path.Combine(final, "unexpected.DLL");
            File.WriteAllText(extra, "busy");
            using (File.Open(extra, FileMode.Open, FileAccess.Read, FileShare.None))
            {
                string isolated = ConcurrentInstall();
                if (isolated == final || !File.Exists(extra))
                    throw new Exception("Unexpected libraries require a fresh runtime without disturbing busy files.");
                final = isolated;
            }

            // No special symlink privilege is required on Unix.
            if (!OperatingSystem.IsWindows())
            {
                string outside = Path.Combine(folder.FullName, "outside");
                File.WriteAllText(outside, Core);
                string link = Path.Combine(final, Core);
                File.Delete(link);
                File.CreateSymbolicLink(link, outside);
                if (Install() == final || File.ReadAllText(outside) != Core)
                    throw new Exception("Linked files must not be trusted, even when their contents match.");
                string linkedRoot = Path.Combine(folder.FullName, "linked-root");
                Directory.CreateSymbolicLink(linkedRoot, folder.FullName);
                try { InstallAtLink(archive, linkedRoot); }
                finally { Directory.Delete(linkedRoot); }
            }
            Console.WriteLine("Engine extraction, cache integrity, concurrent repair and preservation checks passed.");
        }
        finally { folder.Delete(recursive: true); }
    }

    private static void InstallAtLink(byte[] archive, string path)
    {
        try { Load(archive, path); }
        catch (IOException) { return; }
        throw new Exception("Engine extraction must reject a linked parent.");
    }

    private static string Load(byte[] bytes, string path, string? digest = null)
    {
        using var stream = new MemoryStream(bytes);
        return EngineBundle.Install(stream, digest ?? Convert.ToHexString(SHA256.HashData(bytes)), path);
    }

    private static void Reject(Action install)
    {
        try { install(); }
        catch (InvalidDataException) { return; }
        throw new Exception("An unverified or incomplete embedded engine must not be used.");
    }

    private static byte[] Package(IEnumerable<string> files)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (string name in files)
            {
                using var writer = new StreamWriter(zip.CreateEntry("engine/" + name).Open());
                writer.Write(name);
            }
        }
        return bytes.ToArray();
    }
}
