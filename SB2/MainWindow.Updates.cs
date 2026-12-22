using System.Diagnostics;
using System.Windows;

namespace SB2;

public partial class MainWindow
{
    private CancellationTokenSource? updateCheck;
    private AppRelease? available;
    private CancellationTokenSource? installCancellation;
    private bool installing => installCancellation != null;

    private void VisitHome(object sender, RoutedEventArgs e) => OpenPage("https://thomas455.me/");
    private void VisitReleases(object sender, RoutedEventArgs e) => OpenPage(UpdateService.ReleasesPage);

    private void OpenPage(string url)
    {
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法打开浏览器"); }
    }

    private async void UpdateClick(object sender, RoutedEventArgs e)
    {
        if (link != null || reconnect != null || opening || closing)
        {
            UpdateStatus.Text = "请先总暂停并确认车辆停稳，断开蓝牙后再更新。";
            return;
        }
        await CheckUpdatesAsync();
    }

    internal async Task CheckUpdatesAsync(Func<CancellationToken, Task<AppRelease?>>? checkVersion = null)
    {
        if (updateCheck != null || installing) return;
        using var check = updateCheck = new CancellationTokenSource();
        available = null;
        UpdateHeading.Text = "检查应用更新";
        UpdateMessage.Text = $"当前版本 v{UpdateService.CurrentVersion.ToString(3)}，正在查询 GitCode…";
        Notes.Text = "可选择暂不更新，稍后在工作台底部重新检查。";
        Install.Visibility = Visibility.Visible;
        Install.IsEnabled = false;
        Install.Content = "立即更新";
        Skip.Content = "暂不更新";
        DownloadProgress.Visibility = Visibility.Visible;
        DownloadProgress.IsIndeterminate = true;
        UpdateOverlay.Visibility = Visibility.Visible;
        Workspace.IsEnabled = false;
        Skip.Focus();
        try
        {
            var release = await (checkVersion ?? UpdateService.CheckAsync)(check.Token);
            if (check.IsCancellationRequested) return;
            available = release;
            bool newer = release?.IsNewer == true;
            UpdateHeading.Text = newer ? $"发现新版本 {release!.Tag}" : "应用更新";
            UpdateMessage.Text = UpdateStatus.Text = release == null ? $"当前版本 {UpdateService.CurrentVersion.ToString(3)}，GitCode 暂无正式发布版本。" :
                !newer ? $"当前版本 v{UpdateService.CurrentVersion.ToString(3)} 已是最新。" :
                release.FileName == null ? $"发现 {release.Tag}，暂无可验证的 Windows 更新包，可查看发布页。" :
                $"从 v{UpdateService.CurrentVersion.ToString(3)} 更新至 {release.Tag}？确认后将下载 {release.FileName}，覆盖原程序并重启，不保留旧版备份。";
            Notes.Text = newer ? release!.Notes : "每次启动都会检查更新，也可在工作台底部选择「立即更新」。";
            Skip.Content = newer ? "暂不更新" : "进入工作台";
            Install.IsEnabled = newer;
            Install.Visibility = newer ? Visibility.Visible : Visibility.Collapsed;
            if (newer && release!.FileName == null) Install.Content = "查看发布页";
        }
        catch (Exception ex) when (!check.IsCancellationRequested)
        {
            UpdateHeading.Text = "暂时无法检查更新";
            UpdateMessage.Text = UpdateStatus.Text = "请检查网络或稍后重试。离线时仍可使用工作台。";
            Notes.Text = ex is OperationCanceledException ? "连接 GitCode 超时" : ex.Message;
            Install.Content = "重试";
            Install.IsEnabled = true;
        }
        catch (Exception) when (check.IsCancellationRequested) { }
        finally
        {
            if (updateCheck == check)
            {
                updateCheck = null;
                DownloadProgress.Visibility = Visibility.Collapsed;
            }
        }
    }

    private void SkipClick(object sender, RoutedEventArgs e)
    {
        if (installing)
        {
            installCancellation!.Cancel();
            Skip.IsEnabled = false;
            UpdateMessage.Text = "正在取消下载…";
            return;
        }
        updateCheck?.Cancel();
        updateCheck = null;
        UpdateOverlay.Visibility = Visibility.Collapsed;
        Workspace.IsEnabled = true;
        if (string.IsNullOrEmpty(UpdateStatus.Text)) UpdateStatus.Text = "本次已跳过检查，可随时重新检查 GitCode 发布版本。";
        Render();
    }

    private async void InstallClick(object sender, RoutedEventArgs e)
    {
        if (installing || exiting || link != null || reconnect != null) return;
        if (available == null) { await CheckUpdatesAsync(); return; }
        if (available.FileName == null) { VisitReleases(this, e); return; }
        using var cancellation = installCancellation = new CancellationTokenSource();
        Install.IsEnabled = false;
        Skip.Content = "取消下载";
        DownloadProgress.IsIndeterminate = true;
        DownloadProgress.Visibility = Visibility.Visible;
        UpdateHeading.Text = "正在下载并校验更新";
        var progress = new Progress<int>(value =>
        {
            if (installCancellation != cancellation || cancellation.IsCancellationRequested) return;
            DownloadProgress.IsIndeterminate = false;
            DownloadProgress.Value = value;
            UpdateMessage.Text = $"{available.FileName}   ·   {value}%";
        });
        try
        {
            await UpdateService.InstallAsync(available, progress, cancellation.Token);
            allowClose = true;
            Close();
        }
        catch (Exception ex)
        {
            installCancellation = null;
            Skip.Content = "暂不更新";
            UpdateHeading.Text = "更新未完成";
            UpdateStatus.Text = UpdateMessage.Text = ex is OperationCanceledException ? "已取消下载。" : ex.Message;
            Notes.Text = "可重试或前往发布页下载。";
            DownloadProgress.Visibility = Visibility.Collapsed;
            Install.IsEnabled = Skip.IsEnabled = true;
            Install.Content = "重试";
            available = null;
        }
    }
}
