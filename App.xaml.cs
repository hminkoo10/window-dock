using System;
using System.ComponentModel;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;

namespace WindowDock;

public partial class App : Application
{
    public static string DisplayName { get; } = typeof(App).Assembly.GetName().Name!;
    public static Version CurrentVersion { get; } =
        Version.Parse(typeof(App).Assembly.GetName().Version!.ToString(3));

    private Mutex? instance;
    private Mutex? installationGuard;
    private EventWaitHandle? showRequest;
    private RegisteredWaitHandle? listener;
    private bool ownsInstance;
    private bool sessionEnding;
    private Action? installAfterExit;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        var identity = Environment.UserName + "|" + Path.GetFullPath(Preferences.DataDirectory).ToUpperInvariant();
        var name = @"Local\WindowDock." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity)));
        showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, name + ".Show");
        instance = new Mutex(true, name, out ownsInstance);
        if (!ownsInstance)
        {
            showRequest.Set();
            Shutdown();
            return;
        }

        installationGuard = new Mutex(false, @"Local\WindowDock.Installation");
        var window = new MainWindow();
        MainWindow = window;
        window.Show();
        listener = ThreadPool.RegisterWaitForSingleObject(showRequest, (_, _) =>
            Dispatcher.BeginInvoke(new Action(window.ShowDashboard)), null, Timeout.Infinite, false);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        listener?.Unregister(null);
        showRequest?.Dispose();
        installationGuard?.Dispose();
        if (ownsInstance)
            instance?.ReleaseMutex();
        instance?.Dispose();

        if (!sessionEnding && e.ApplicationExitCode == 0 && installAfterExit is not null)
        {
            try
            {
                installAfterExit();
            }
            catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException
                or InvalidOperationException or Win32Exception)
            {
                MessageBox.Show("업데이트 설치 파일을 열지 못했습니다. 앱을 다시 열어 업데이트를 확인하세요.",
                    DisplayName, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        base.OnExit(e);
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        sessionEnding = true;
        base.OnSessionEnding(e);
        if (e.Cancel) sessionEnding = false;
    }

    internal void ScheduleUpdate(PreparedUpdate update, string directory, bool quiet)
    {
        installAfterExit = () => UpdateService.LaunchInstaller(update, directory, quiet);
    }
}
