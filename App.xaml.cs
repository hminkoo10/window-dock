using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;

namespace WindowDock;

public partial class App : Application
{
    public static string DisplayName { get; } = typeof(App).Assembly.GetName().Name!;

    private Mutex? instance;
    private Mutex? installationGuard;
    private EventWaitHandle? showRequest;
    private RegisteredWaitHandle? listener;
    private bool ownsInstance;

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
        base.OnExit(e);
    }
}
