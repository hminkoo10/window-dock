using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace WindowDock;

internal sealed class Preferences
{
    internal static string DataDirectory { get; } = GetDataDirectory();
    private static string SettingsFile => Path.Combine(DataDirectory, "settings.json");

    public List<string> Paths { get; set; } = [];
    public Shortcut ToggleShortcut { get; set; } = Shortcut.Default;
    public Shortcut RestoreShortcut { get; set; } = Shortcut.RestoreDefault;
    public Shortcut ForegroundShortcut { get; set; } = Shortcut.ForegroundDefault;
    public bool KeepHidden { get; set; }
    public bool CloseToTray { get; set; } = true;
    public int OpacityPercent { get; set; } = 100;
    public bool CheckForUpdates { get; set; } = true;
    public bool InstallUpdatesOnExit { get; set; }

    internal static Preferences Load()
    {
        try
        {
            return Read(SettingsFile) ?? Read(SettingsFile + ".bak") ?? new Preferences();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new Preferences();
        }
    }

    internal bool Save()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var temporaryPath = SettingsFile + ".tmp";
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(this));
            if (File.Exists(SettingsFile))
                File.Replace(temporaryPath, SettingsFile, SettingsFile + ".bak");
            else
                File.Move(temporaryPath, SettingsFile);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Preferences? Read(string path)
    {
        try
        {
            return File.Exists(path) ? JsonSerializer.Deserialize<Preferences>(File.ReadAllText(path)) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string GetDataDirectory()
    {
        var overridePath = Environment.GetEnvironmentVariable("WINDOWDOCK_DATA_DIRECTORY");
        return !string.IsNullOrWhiteSpace(overridePath) && Path.IsPathFullyQualified(overridePath)
            ? overridePath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WindowDock");
    }
}
