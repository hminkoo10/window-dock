using System;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;

namespace WindowDock;

public partial class MainWindow
{
    private readonly UpdateService updateService = new();
    private readonly CancellationTokenSource updateCancellation = new();
    private readonly DispatcherTimer updateTimer = new(DispatcherPriority.Background);
    private string? installDirectory;
    private UpdateRelease? availableUpdate;
    private PreparedUpdate? preparedUpdate;
    private bool updating;
    private bool installRequested;

    private void InitializeUpdates()
    {
        installDirectory = UpdateService.GetInstalledDirectory();
        var installed = installDirectory is not null;
        UpdateVersion.Text = $"현재 {App.CurrentVersion}";
        UpdateAutoCheck.IsChecked = preferences.CheckForUpdates;
        UpdateAutoInstall.IsChecked = preferences.InstallUpdatesOnExit;
        UpdateAutoCheck.IsEnabled = installed;
        UpdateAutoInstall.IsEnabled = installed;
        UpdateStatus.Text = installed ? "새 버전을 확인할 수 있습니다." : "업데이트는 설치판에서 사용할 수 있습니다.";
        UpdateButtons();

        updateTimer.Interval = TimeSpan.FromHours(6);
        updateTimer.Tick += CheckUpdatesOnTimer;
        if (installed && preferences.CheckForUpdates)
        {
            updateTimer.Start();
            Dispatcher.BeginInvoke(new Action(() => _ = RunUpdateActionAsync(install: false)),
                DispatcherPriority.Background);
        }
    }

    private void CheckUpdatesOnTimer(object? sender, EventArgs e) =>
        _ = RunUpdateActionAsync(install: false);

    private async Task RunUpdateActionAsync(bool install)
    {
        if (installDirectory is null || updating || updateCancellation.IsCancellationRequested) return;
        updating = true;
        UpdateButtons();
        UpdateStatus.Text = install ? "업데이트 파일 받는 중…" : "새 버전 확인 중…";
        var cancellation = updateCancellation.Token;

        try
        {
            if (!install)
            {
                availableUpdate = await updateService.CheckAsync(App.CurrentVersion, cancellation);
                if (preparedUpdate?.Release != availableUpdate) preparedUpdate = null;
            }

            if (availableUpdate is not { } release)
            {
                UpdateStatus.Text = "최신 버전을 사용 중입니다.";
                return;
            }

            if ((install || preferences.InstallUpdatesOnExit) && preparedUpdate is null)
            {
                UpdateStatus.Text = $"버전 {release.Version} 받는 중…";
                preparedUpdate = await updateService.DownloadAsync(release, cancellation);
            }

            if (install)
            {
                installRequested = true;
                ExitApp();
                return;
            }

            ShowAvailableUpdate();
        }
        catch (OperationCanceledException) when (updateCancellation.IsCancellationRequested)
        {
            // Closing the app cancels background work.
        }
        catch (Exception error) when (error is HttpRequestException or IOException or InvalidDataException
            or JsonException or UnauthorizedAccessException or OperationCanceledException or TimeoutException)
        {
            UpdateStatus.Text = "업데이트를 확인하거나 받지 못했습니다. 다시 시도하세요.";
        }
        finally
        {
            updating = false;
            UpdateButtons();
        }
    }

    private void ShowAvailableUpdate()
    {
        if (availableUpdate is not { } release) return;
        UpdateStatus.Text = preparedUpdate is not null && preferences.InstallUpdatesOnExit
            ? $"버전 {release.Version} 준비됨. 앱을 종료하면 설치합니다."
            : $"버전 {release.Version}을 설치할 수 있습니다.";
    }

    private void UpdateButtons()
    {
        var canCheck = installDirectory is not null && !updating;
        UpdateCheckButton.IsEnabled = canCheck;
        UpdateInstallButton.IsEnabled = !updating;
        UpdateInstallButton.Visibility = availableUpdate is null ? Visibility.Collapsed : Visibility.Visible;
        QuickUpdateButton.IsEnabled = canCheck;
        QuickUpdateButton.Content = updating ? "업데이트 중…" : availableUpdate is null ? "업데이트 확인" : "업데이트 설치";
    }

    private void UpdateAutoCheckClick(object sender, RoutedEventArgs e)
    {
        preferences.CheckForUpdates = UpdateAutoCheck.IsChecked == true;
        SavePreferences();
        if (preferences.CheckForUpdates)
        {
            updateTimer.Start();
            _ = RunUpdateActionAsync(install: false);
        }
        else
        {
            updateTimer.Stop();
        }
    }

    private void UpdateAutoInstallClick(object sender, RoutedEventArgs e)
    {
        preferences.InstallUpdatesOnExit = UpdateAutoInstall.IsChecked == true;
        SavePreferences();
        if (preferences.InstallUpdatesOnExit && preparedUpdate is null)
            _ = RunUpdateActionAsync(install: false);
        else
            ShowAvailableUpdate();
    }

    private void UpdateCheckClick(object sender, RoutedEventArgs e) =>
        _ = RunUpdateActionAsync(install: false);

    private void UpdateInstallClick(object sender, RoutedEventArgs e) =>
        _ = RunUpdateActionAsync(install: true);

    private void QuickUpdateClick(object sender, RoutedEventArgs e)
    {
        QuickUpdateStatus.Visibility = Visibility.Visible;
        _ = RunUpdateActionAsync(install: availableUpdate is not null);
    }

    private void ScheduleUpdateOnClose()
    {
        updateTimer.Stop();
        updateCancellation.Cancel();
        if (installDirectory is { } directory && preparedUpdate is { } update &&
            (installRequested || preferences.InstallUpdatesOnExit))
        {
            ((App)Application.Current).ScheduleUpdate(update, directory, quiet: !installRequested);
        }
    }
}
