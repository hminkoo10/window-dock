using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace WindowDock;

internal sealed class StartupRegistration
{
    private const long MaxShortcutBytes = 1024 * 1024;
    private const uint RawPath = 0x0004;
    private const int StorageRead = 0;
    private const int PathBufferLength = 260;
    private const uint GenericRead = 0x80000000;
    private const uint DeleteAccess = 0x00010000;
    private const uint OpenExisting = 3;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint BackupSemantics = 0x02000000;
    private const int FileDispositionInfo = 4;

    private readonly string startupDirectory;
    private readonly string executablePath;
    private readonly string shortcutPath;

    internal StartupRegistration(string startupDirectory, string executablePath, string shortcutName)
    {
        if (!Path.IsPathFullyQualified(startupDirectory) || !Path.IsPathFullyQualified(executablePath))
            throw new ArgumentException("Startup registration requires absolute paths.");
        if (!string.Equals(Path.GetExtension(shortcutName), ".lnk", StringComparison.OrdinalIgnoreCase) ||
            shortcutName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new ArgumentException("Expected a shortcut file name ending in .lnk.", nameof(shortcutName));
        }

        this.startupDirectory = Path.GetFullPath(startupDirectory);
        this.executablePath = Path.GetFullPath(executablePath);
        shortcutPath = Path.Combine(this.startupDirectory, shortcutName);
    }

    internal static StartupRegistration? ForCurrentApp()
    {
        if (Environment.ProcessPath is not string executable ||
            !string.Equals(Path.GetFileName(executable), App.DisplayName + ".exe", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(executable), Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory),
                StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var directory = Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify);
        return Path.IsPathFullyQualified(directory) ? new StartupRegistration(directory, executable, App.DisplayName + ".lnk") : null;
    }

    internal bool IsEnabled() => ReadRegistration() == LinkState.Owned;

    internal void SetEnabled(bool enabled)
    {
        if (enabled) AddShortcut();
        else RemoveShortcut();
    }

    private void AddShortcut()
    {
        var state = ReadRegistration();
        if (state == LinkState.Owned) return;
        if (state == LinkState.Unrelated) throw ShortcutConflict();

        Directory.CreateDirectory(startupDirectory);
        var temporary = Path.Combine(startupDirectory, $".windowdock-{Guid.NewGuid():N}.tmp");
        try
        {
            object shellLink = new ShellLink();
            try
            {
                var link = (IShellLinkW)shellLink;
                link.SetPath(executablePath);
                link.SetWorkingDirectory(Path.GetDirectoryName(executablePath)!);
                link.SetArguments(string.Empty);
                link.SetDescription(Path.GetFileNameWithoutExtension(executablePath));
                ((IPersistFile)shellLink).Save(temporary, false);
            }
            finally
            {
                Marshal.FinalReleaseComObject(shellLink);
            }

            if (!PointsToApp(temporary)) throw new IOException("Could not verify the new startup shortcut.");
            try
            {
                File.Move(temporary, shortcutPath, overwrite: false);
            }
            catch (IOException)
            {
                state = ReadRegistration();
                if (state == LinkState.Unrelated) throw ShortcutConflict();
                if (state != LinkState.Owned) throw;
            }
        }
        finally
        {
            DeleteTemporary(temporary);
        }
    }

    private void RemoveShortcut()
    {
        using var handle = CreateFileW(shortcutPath, GenericRead | DeleteAccess, (uint)FileShare.Read, 0,
            OpenExisting, OpenReparsePoint | BackupSemantics, 0);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            if (error is 2 or 3) return;
            throw new Win32Exception(error);
        }

        if (IsNonFile(File.GetAttributes(handle))) return;
        using var original = new FileStream(handle, FileAccess.Read);
        if (original.Length > MaxShortcutBytes) return;

        // IPersistFile opens a path, so inspect a copy from the locked handle before deleting that handle's entry.
        var snapshot = Path.Combine(Path.GetTempPath(), $"windowdock-{Guid.NewGuid():N}.lnk");
        try
        {
            using (var copy = new FileStream(snapshot, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                original.CopyTo(copy);

            if (!PointsToApp(snapshot)) return;
            byte deleteOnClose = 1;
            if (!SetFileInformationByHandle(handle, FileDispositionInfo, in deleteOnClose, sizeof(byte)))
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        finally
        {
            DeleteTemporary(snapshot);
        }
    }

    private LinkState ReadRegistration()
    {
        try
        {
            if (IsNonFile(File.GetAttributes(shortcutPath))) return LinkState.Unrelated;
            using var guard = File.Open(shortcutPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            return IsNonFile(File.GetAttributes(guard.SafeFileHandle)) || guard.Length > MaxShortcutBytes || !PointsToApp(shortcutPath)
                ? LinkState.Unrelated : LinkState.Owned;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return LinkState.Missing;
        }
    }

    private bool PointsToApp(string path)
    {
        object shellLink = new ShellLink();
        try
        {
            ((IPersistFile)shellLink).Load(path, StorageRead);
            var link = (IShellLinkW)shellLink;
            var target = new StringBuilder(PathBufferLength);
            var arguments = new StringBuilder(PathBufferLength);
            if (link.GetPath(target, target.Capacity, 0, RawPath) != 0 ||
                link.GetArguments(arguments, arguments.Capacity) != 0 || arguments.Length != 0)
            {
                return false;
            }

            var expanded = Environment.ExpandEnvironmentVariables(target.ToString());
            return Path.IsPathFullyQualified(expanded) &&
                string.Equals(Path.GetFullPath(expanded), executablePath, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception error) when (error is COMException or ArgumentException or NotSupportedException)
        {
            return false;
        }
        finally
        {
            Marshal.FinalReleaseComObject(shellLink);
        }
    }

    private static bool IsNonFile(FileAttributes attributes) =>
        (attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0;

    private static InvalidOperationException ShortcutConflict() =>
        new("A different startup entry already uses this shortcut name.");

    private static void DeleteTemporary(string path)
    {
        try { File.Delete(path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }

    private enum LinkState { Missing, Owned, Unrelated }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLink { }

    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IShellLinkW
    {
        [PreserveSig]
        int GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder path, int capacity, nint findData, uint flags);
        void GetIDList(out nint idList);
        void SetIDList(nint idList);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder description, int capacity);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string description);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder directory, int capacity);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        [PreserveSig]
        int GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int capacity);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out ushort hotkey);
        void SetHotkey(ushort hotkey);
        void GetShowCmd(out int command);
        void SetShowCmd(int command);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder iconPath, int capacity, out int iconIndex);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string iconPath, int iconIndex);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(nint ownerWindow, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string path);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, nint security,
        uint disposition, uint flags, nint templateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(SafeFileHandle file, int informationClass,
        in byte information, uint informationSize);
}
