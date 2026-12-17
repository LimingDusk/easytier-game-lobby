using System.Windows;
using System.Windows.Input;

namespace GameLobby;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        if (args is ["--check-engine"]) return CheckEngine();
        using var ready = UpdateRestart.OpenReadySignal(args);
        var installation = UpdateInstallation.ForRelease();
        using var relaunched = ready is null && !UpdateRestart.SkipRedirect(args, (Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            ? installation?.TryLaunchInstalledUpdate() : null;
        if (relaunched is not null) return 0;

        var app = new Application();
        var window = new Lobby(installation);
        if (ready is not null) window.ContentRendered += (_, _) => ready.Set();
        return app.Run(window);
    }

    private static int CheckEngine()
    {
        var log = new SessionLog(Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "EasyTierGameLobby", "Logs"));
        try
        {
            string parent = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (string.IsNullOrEmpty(parent)) throw new DirectoryNotFoundException();
            string sandbox = Path.Combine(parent, $"EasyTierGameLobbyCheck-{Guid.NewGuid():N}");
            Directory.CreateDirectory(sandbox);
            try
            {
                string directory = EngineBundle.LocateBundled(sandbox);
                Task.Run(async () =>
                {
                    await using var tunnel = new Tunnel(log, directory);
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
                    await tunnel.CheckEngineAsync(timeout.Token);
                }).GetAwaiter().GetResult();
            }
            finally { Directory.Delete(sandbox, recursive: true); }
            return 0;
        }
        catch (Exception error)
        {
            log.Write($"内核自检失败 {error}");
            return 1;
        }
    }
}
