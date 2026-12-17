using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;

namespace GameLobby;

public partial class Lobby
{
    private readonly CancellationTokenSource updateLifetime = new();
    private CancellationTokenSource? updateCancellation;
    private UpdateInstallation? updateInstallation;
    private GitHubUpdates? updateSource;
    private UpdatePackage? offeredUpdate;
    private bool checkingUpdate, applyingUpdate, closeAfterUpdate;

    private void InitializeUpdates(UpdateInstallation? installation, GitHubUpdates? source)
    {
        updateInstallation = installation;
        updateSource = installation is null ? null : source ?? new();
        updateButton.Click += (_, _) => SwitchUpdates(true);
        updatesPage.actionButton.Click += async (_, _) => await UpdateClickedAsync();
        updateLabel.Text = "软件更新";
        updateButton.ToolTip = $"软件更新 · 当前版本 {SessionLog.Version}";
        AutomationProperties.SetName(updateButton, updateLabel.Text);
        githubButton.Click += (_, _) =>
        {
            try
            {
                using var browser = Process.Start(new ProcessStartInfo(GitHubUpdates.RepositoryUrl) { UseShellExecute = true });
            }
            catch (Exception error) when (error is Win32Exception or InvalidOperationException)
            {
                ReportFailure("无法打开 GitHub", error);
            }
        };
        if (installation is not null) Loaded += CheckOnLoad;
        else updatesPage.ShowOffer(null, "无法自动更新", "当前运行环境不支持自动更新。", enabled: false);
        Closed += (_, _) =>
        {
            updateLifetime.Cancel();
            updateSource?.Dispose();
            updateLifetime.Dispose();
        };
    }

    private async void CheckOnLoad(object sender, RoutedEventArgs e)
    {
        Loaded -= CheckOnLoad;
        await CheckUpdatesAsync(manual: false);
    }

    private async Task CheckUpdatesAsync(bool manual)
    {
        if (checkingUpdate || updateInstallation is null || updateSource is null) return;
        var token = updateLifetime.Token;
        checkingUpdate = true;
        updatesPage.ShowOffer(null, "检查中…", "正在检查 GitHub 发行版…", enabled: false);
        string? failure = null;
        try
        {
            offeredUpdate = await updateSource.CheckAsync(updateInstallation.Current, token);
            if (manual && offeredUpdate is null && !token.IsCancellationRequested)
                status.Text = "当前已是最新版本。";
        }
        catch (Exception error) when (UpdateFailure(error))
        {
            if (token.IsCancellationRequested) return;
            failure = "暂时无法检查更新，请稍后重试。";
            if (manual) status.Text = failure;
            LogUpdateFailure("检查更新", error);
        }
        finally
        {
            checkingUpdate = false;
            if (!token.IsCancellationRequested) ShowUpdateOffer(notice: failure, error: failure != null);
        }
    }

    private async Task UpdateClickedAsync()
    {
        if (applyingUpdate)
        {
            StopUpdate("正在暂停更新…");
            return;
        }
        if (offeredUpdate is not { } package || updateInstallation is null || updateSource is null)
        {
            await CheckUpdatesAsync(manual: true);
            return;
        }
        if (starting || stopping || closeAfterRoom || tunnel.HasCore || currentRoom is not null)
        {
            status.Text = "离开房间后可以安装更新。";
            return;
        }
        var answer = MessageBox.Show(this, $"安装 {package.Tag} 并重新打开联机大厅？",
            "安装更新", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No);
        if (answer != MessageBoxResult.Yes) return;

        applyingUpdate = true;
        closeAfterUpdate = false;
        host.IsEnabled = join.IsEnabled = false;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(updateLifetime.Token);
        updateCancellation = cancellation;
        SetUpdatePanel(true);
        var progress = new Progress<UpdateProgress>(update =>
        {
            if (!ReferenceEquals(updateCancellation, cancellation) || cancellation.IsCancellationRequested) return;
            ShowUpdateProgress(update);
        });
        bool restarted = false;
        string nextAction = "安装更新";
        string? notice = null;
        bool failed = false;
        try
        {
            await Task.Run(() => updateInstallation.ApplyAsync(updateSource, package, progress, cancellation.Token));
            restarted = true;
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            nextAction = "继续更新";
            status.Text = notice = "更新已暂停，再次点击可继续。";
        }
        catch (Exception error) when (UpdateFailure(error))
        {
            nextAction = "重试更新";
            if (error is NewerUpdateInstalledException or
                HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone })
                offeredUpdate = null;
            failed = true;
            status.Text = notice = UpdateFailureMessage(error);
            LogUpdateFailure("安装更新", error);
        }
        finally
        {
            applyingUpdate = false;
            updateCancellation = null;
            host.IsEnabled = join.IsEnabled = true;
            SetUpdatePanel(false, nextAction, notice, failed);
        }
        if (restarted || closeAfterUpdate) Close();
    }

    private bool CancelUpdateForClose()
    {
        if (!applyingUpdate) return false;
        closeAfterUpdate = true;
        StopUpdate("正在结束更新…");
        return true;
    }

    private void StopUpdate(string message)
    {
        updateCancellation?.Cancel();
        updatesPage.StopTransfer(message);
    }

    internal void SetUpdatePanel(bool active, string nextAction = "安装更新", string? notice = null, bool error = false)
    {
        if (active)
        {
            SwitchUpdates(true);
            updatesPage.StartTransfer();
        }
        else ShowUpdateOffer(nextAction, notice, error);
        togglePage.IsEnabled = !active;
        backButton.IsEnabled = more.IsEnabled = !active;
        footerTools.Visibility = Visible(!active);
    }

    internal void ShowUpdateProgress(UpdateProgress update) => updatesPage.ShowProgress(update);

    private void ShowUpdateOffer(string nextAction = "安装更新", string? notice = null, bool error = false)
    {
        if (offeredUpdate is { } package)
        {
            updateButton.SetResourceReference(ForegroundProperty, "Accent");
            updateLabel.Text = "发现更新";
            updateButton.ToolTip = $"新版本 {package.Tag}";
        }
        else
        {
            updateButton.ClearValue(ForegroundProperty);
            updateLabel.Text = "软件更新";
            updateButton.ToolTip = notice ?? $"当前版本 {SessionLog.Version}";
        }
        AutomationProperties.SetName(updateButton, updateLabel.Text);
        updatesPage.ShowOffer(offeredUpdate, offeredUpdate == null ? "检查更新" : nextAction, notice, error: error);
    }

    private static bool UpdateFailure(Exception error) => error is HttpRequestException or IOException or
        InvalidDataException or JsonException or OperationCanceledException or UnauthorizedAccessException or
        Win32Exception or InvalidOperationException;

    private static string UpdateFailureMessage(Exception error) => error switch
    {
        HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Gone } =>
            "该发行包已不可用，请重新检查更新。",
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
            "GitHub 暂时拒绝下载，请稍后重试。",
        HttpRequestException => "更新下载中断，点击「重试更新」继续。",
        InvalidDataException or InvalidOperationException => error.Message,
        UnauthorizedAccessException => "无法访问更新目录，请重试或从 GitHub 下载。",
        IOException => "更新文件读写失败，请检查磁盘空间后重试。",
        Win32Exception => "新版联机大厅无法启动，请重试。",
        _ => "更新没有安装完成，请重试。"
    };

    private void LogUpdateFailure(string operation, Exception error)
    {
        string detail = error switch
        {
            HttpRequestException { StatusCode: { } statusCode } => $"HTTP {(int)statusCode}",
            HttpRequestException { InnerException: { } reason } => $"{reason.GetType().Name} 0x{reason.HResult:X8}",
            Win32Exception windows => $"Win32 {windows.NativeErrorCode}",
            _ => $"{error.GetType().Name} 0x{error.HResult:X8}"
        };
        log.Write($"{operation}失败（{detail}）");
    }
}
