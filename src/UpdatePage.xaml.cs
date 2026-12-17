using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace GameLobby;

public partial class UpdatePage : UserControl
{
    private static readonly string CurrentTag = "v" + SessionLog.Version.TrimStart('v');

    public UpdatePage() => InitializeComponent();

    internal void ShowOffer(UpdatePackage? package, string action, string? notice = null,
        bool enabled = true, bool error = false)
    {
        transferPanel.Visibility = Visibility.Collapsed;
        updateTitle.Text = $"联机大厅 {package?.Tag ?? CurrentTag}";
        updateNotice.Text = notice ?? (package == null ? "当前已是最新版本。"
            : $"当前版本 {CurrentTag} · 完整包 {SizeLabel(package.Size)}");
        updateNotice.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "Muted");
        updateHint.Text = package == null ? "可在 GitHub 查看发行版本。" : "安装前请先离开房间，完成后将重启大厅。";
        bool fullPackage = package is { Manifest: null };
        planTitle.Text = fullPackage ? "完整更新包" : "增量优先";
        planNote.Text = fullPackage ? "此版本未提供增量清单，将下载完整包。"
            : $"清单可用时，最多并发下载 {GitHubUpdates.ParallelRanges} 个区间。";
        digest.ToolTip = package?.Sha256;
        updateGlyph.Kind = package != null ? "export" : notice == null ? "check" : "refresh";
        actionIcon.Kind = package == null ? "refresh" : "export";
        actionIcon.Visibility = Visibility.Visible;
        pauseIcon.Visibility = Visibility.Collapsed;
        SetAction(action, enabled);
    }

    internal void StartTransfer()
    {
        transferPanel.Visibility = pauseIcon.Visibility = Visibility.Visible;
        actionIcon.Visibility = Visibility.Collapsed;
        updateNotice.SetResourceReference(TextBlock.ForegroundProperty, "Muted");
        updateNotice.Text = $"当前版本 {CurrentTag}";
        updateHint.Text = "校验通过后将自动重启大厅。";
        updateStage.Text = "正在准备更新…";
        updateRoute.Text = updateSpeed.Text = updateTraffic.Text = "";
        updateBar.Value = 0;
        SetAction("暂停更新", true);
    }

    private void SetAction(string label, bool enabled)
    {
        actionLabel.Text = label;
        AutomationProperties.SetName(actionButton, label);
        actionButton.IsEnabled = enabled;
    }

    internal void StopTransfer(string message)
    {
        actionButton.IsEnabled = false;
        updateStage.Text = message;
        updateSpeed.Text = "";
    }

    internal void ShowProgress(UpdateProgress update)
    {
        updateStage.Text = update.Phase switch
        {
            UpdatePhase.Retrying => $"重试 {update.Retry}/{GitHubUpdates.DownloadRetries} · {update.Percent}%",
            UpdatePhase.Verifying => "正在校验完整更新包…",
            UpdatePhase.Starting => "正在打开新版联机大厅…",
            _ when update.DownloadBytes == 0 => $"复用本机数据 {update.Percent}%",
            _ when update.DownloadBytes != null => $"增量更新 {update.Percent}%",
            _ => $"下载更新 {update.Percent}%"
        };
        bool transferring = update.TotalBytes > 0 && update.Phase is UpdatePhase.Downloading or UpdatePhase.Retrying;
        updateBar.Value = update.Phase == UpdatePhase.Starting ? 100 : update.Percent;
        updateRoute.Text = transferring ? update.Route ?? "" : "";
        updateTraffic.Text = transferring && update.TotalBytes is long bytes
            ? $"已收 {SizeLabel(update.ReceivedBytes)} · 预计 {SizeLabel(bytes)}" : "";
        updateSpeed.Text = transferring && update.Phase == UpdatePhase.Downloading
            ? $"{SizeLabel(update.BytesPerSecond)}/s" : "";
    }

    private static string SizeLabel(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024d:0.#} KiB",
        _ => $"{bytes / (1024d * 1024):0.##} MiB"
    };
}
