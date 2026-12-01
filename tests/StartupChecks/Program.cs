namespace WindowDock;

internal static class Program
{
    private const string ShortcutName = "로그인할 때 시작.lnk";

    [STAThread]
    private static void Main()
    {
        var scratch = Directory.CreateTempSubdirectory("WindowDock-StartupChecks-");
        try
        {
            var startupDirectory = Path.Combine(scratch.FullName, "시작 프로그램");
            var shortcutPath = Path.Combine(startupDirectory, ShortcutName);
            var app = CopyTestExecutable(scratch.FullName, App.DisplayName);
            var otherApp = CopyTestExecutable(scratch.FullName, "다른 프로그램");
            var startup = new StartupRegistration(startupDirectory, app, ShortcutName);

            CheckLifecycle(startup, startupDirectory, app, shortcutPath);
            CheckDifferentTarget(startup, startupDirectory, otherApp, shortcutPath);
            Console.WriteLine("PASS startup shortcut lifecycle, Unicode paths, persistence and same-name conflict");
        }
        finally
        {
            scratch.Delete(recursive: true);
        }
    }

    private static string CopyTestExecutable(string directory, string name)
    {
        var target = Path.Combine(directory, $"{name}.exe");
        File.Copy(Environment.ProcessPath ?? throw new InvalidOperationException("Test process path unavailable."), target);
        return target;
    }

    private static void CheckLifecycle(StartupRegistration startup, string directory, string app, string shortcutPath)
    {
        Require(!startup.IsEnabled() && !File.Exists(shortcutPath), "A new registration must be disabled.");
        startup.SetEnabled(false);
        Require(!startup.IsEnabled() && !File.Exists(shortcutPath), "Disabling an absent link must do nothing.");

        startup.SetEnabled(true);
        Require(startup.IsEnabled() && File.Exists(shortcutPath), "Enabling must create a matching shortcut.");
        Require(new StartupRegistration(directory, app, ShortcutName).IsEnabled(),
            "A new registration object must read the enabled shortcut from disk.");

        var firstLink = File.ReadAllBytes(shortcutPath);
        startup.SetEnabled(true);
        Require(startup.IsEnabled() && File.ReadAllBytes(shortcutPath).SequenceEqual(firstLink),
            "Enabling twice must preserve the matching shortcut.");

        startup.SetEnabled(false);
        Require(!startup.IsEnabled() && !File.Exists(shortcutPath), "Disabling must remove the matching shortcut.");
        startup.SetEnabled(false);
        Require(!startup.IsEnabled() && !File.Exists(shortcutPath), "Disabling twice must keep the shortcut absent.");
    }

    private static void CheckDifferentTarget(StartupRegistration startup, string directory, string otherApp, string shortcutPath)
    {
        var other = new StartupRegistration(directory, otherApp, ShortcutName);
        other.SetEnabled(true);
        Require(other.IsEnabled() && !startup.IsEnabled(), "A same-name shortcut to another app must not count as enabled.");
        var otherLink = File.ReadAllBytes(shortcutPath);

        var rejected = false;
        try
        {
            startup.SetEnabled(true);
        }
        catch (InvalidOperationException)
        {
            rejected = true;
        }
        Require(rejected, "Enabling over another app's shortcut must fail.");
        Require(other.IsEnabled() && File.ReadAllBytes(shortcutPath).SequenceEqual(otherLink),
            "A rejected enable must preserve the other app's shortcut.");

        startup.SetEnabled(false);
        Require(!startup.IsEnabled() && other.IsEnabled() && File.ReadAllBytes(shortcutPath).SequenceEqual(otherLink),
            "Disabling must preserve another app's shortcut.");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

internal static class App
{
    internal const string DisplayName = "창을 지배하는 강한 사람이 돼라";
}
