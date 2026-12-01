using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace WindowDock;

public sealed record AppWindow(nint Handle, int ProcessId, string Path, string Title, string AppName, bool IsHidden);

public sealed class WindowController
{
    private const string MarkerPrefix = "WindowDock.Hidden.";
    private const int VisibilityGraceMs = 500;
    private const int HideWindow = 0;
    private const int ShowWithoutActivation = 8;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;
    private const int WsChild = 0x40000000;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExAppWindow = 0x00040000;
    private const int WsExNoActivate = 0x08000000;
    private const uint GwOwner = 4;
    private const uint DwmwaCloaked = 14;
    private const uint QueryLimitedInformation = 0x1000;

    private static readonly HashSet<string> SystemExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "ApplicationFrameHost.exe", "LockApp.exe", "SearchApp.exe", "SearchHost.exe",
        "ShellExperienceHost.exe", "StartMenuExperienceHost.exe", "SystemSettings.exe",
        "Taskmgr.exe", "TextInputHost.exe", "Winlogon.exe"
    };

    private readonly string journalFile = Path.Combine(Preferences.DataDirectory, "hidden-windows.json");
    private readonly Dictionary<nint, TrackedWindow> tracked = new();
    private readonly Dictionary<string, string> appNames = new(StringComparer.OrdinalIgnoreCase);

    public WindowController()
    {
        ReadJournal();
        RestoreAll();
    }

    public IReadOnlyList<AppWindow> ListWindows()
    {
        Reconcile();
        var visible = EnumerateWindows()
            .Where(candidate => candidate.Main &&
                (!tracked.TryGetValue(candidate.Window.Handle, out var entry) || entry.RestoreRequested))
            .Select(candidate => candidate.Window);

        var time = Environment.TickCount64;
        var hidden = tracked.Values.Where(entry => !entry.RestoreRequested ||
                (time - entry.RestorePostedAt >= VisibilityGraceMs && !IsWindowVisible((nint)entry.Snapshot.Handle)))
            .Select(entry => entry.Snapshot).ToArray();
        var mainPaths = hidden.Where(window => window.Main).Select(window => window.Path)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return visible.Concat(hidden.Where(window => window.Main || !mainPaths.Contains(window.Path))
                .Select(window => new AppWindow((nint)window.Handle, window.ProcessId, window.Path,
                    window.Title, window.AppName, true)))
            .OrderBy(window => window.AppName, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(window => window.Title, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
    }

    public int Hide(IEnumerable<string> paths)
    {
        Reconcile();
        var targets = paths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (targets.Count == 0) return 0;

        var windows = EnumerateWindows();
        var roots = windows.Where(window => window.Main && targets.Contains(window.Window.Path))
            .Select(window => window.Window.Handle).ToHashSet();
        var additions = new List<TrackedWindow>();

        foreach (var candidate in windows)
        {
            var app = candidate.Window;
            if (!targets.Contains(app.Path) || (!candidate.Main && !HasOwner(candidate.Owner, roots.Contains)) ||
                tracked.ContainsKey(app.Handle))
            {
                continue;
            }

            var snapshot = new HiddenWindow(app.Handle, app.ProcessId, app.Path, app.Title,
                app.AppName, candidate.WindowClass, MarkerPrefix + Guid.NewGuid().ToString("N"), candidate.Main, false);

            // A fresh per-window marker prevents a recycled HWND from being shown after a restart.
            GetWindowThreadProcessId(app.Handle, out var currentProcessId);
            if (currentProcessId != app.ProcessId || GetWindowClass(app.Handle) != candidate.WindowClass ||
                !IsWindowVisible(app.Handle) || !SetPropW(app.Handle, snapshot.Marker, 1))
            {
                continue;
            }

            var entry = new TrackedWindow(snapshot);
            tracked.Add(app.Handle, entry);
            additions.Add(entry);
        }

        if (additions.Count == 0) return 0;

        // Record recovery information before queuing any change to another window.
        var journalSaved = SaveJournal();
        var hiddenCount = 0;
        foreach (var entry in additions)
        {
            var handle = (nint)entry.Snapshot.Handle;
            if (journalSaved && IsSameWindow(entry.Snapshot) && ShowWindowAsync(handle, HideWindow))
            {
                hiddenCount++;
            }
            else
            {
                Release(entry);
            }
        }

        if (journalSaved && hiddenCount != additions.Count) SaveJournal();
        Reconcile();
        return hiddenCount;
    }

    public int RestoreAll() => RestoreMatching(null);

    public int Restore(IEnumerable<string> paths) => RestoreMatching(paths.ToHashSet(StringComparer.OrdinalIgnoreCase));

    private int RestoreMatching(HashSet<string>? targets)
    {
        Reconcile();
        var restored = 0;
        var time = Environment.TickCount64;

        foreach (var entry in tracked.Values.OrderByDescending(entry => entry.Snapshot.Main))
        {
            var window = entry.Snapshot;
            if (targets is not null && !targets.Contains(window.Path)) continue;
            if (entry.RestoreRequested && time - entry.RestorePostedAt < VisibilityGraceMs) continue;

            // SW_SHOWNA preserves the window's current placement and avoids taking focus.
            if (IsSameWindow(window) && ShowWindowAsync((nint)window.Handle, ShowWithoutActivation))
            {
                entry.RestoreRequested = true;
                entry.RestorePostedAt = time;
                restored++;
            }
        }

        Reconcile();
        return restored;
    }

    private void Reconcile()
    {
        var changed = false;
        foreach (var entry in tracked.Values.ToArray())
        {
            if (!IsSameWindow(entry.Snapshot))
            {
                Release(entry);
                changed = true;
                continue;
            }

            if (!IsWindowVisible((nint)entry.Snapshot.Handle))
            {
                if (!entry.Snapshot.HideObserved)
                {
                    entry.Snapshot = entry.Snapshot with { HideObserved = true };
                    changed = true;
                }
                continue;
            }

            if (entry.Snapshot.HideObserved ||
                (entry.RestoreRequested && Environment.TickCount64 - entry.RestorePostedAt >= VisibilityGraceMs))
            {
                Release(entry);
                changed = true;
            }
        }

        if (changed) SaveJournal();
    }

    private void Release(TrackedWindow entry)
    {
        var window = entry.Snapshot;
        var handle = (nint)window.Handle;
        if (IsSameWindow(window)) RemovePropW(handle, window.Marker);
        tracked.Remove(handle);
    }

    private static bool IsSameWindow(HiddenWindow snapshot)
    {
        var handle = (nint)snapshot.Handle;
        return GetWindowThreadProcessId(handle, out var processId) != 0 && processId == snapshot.ProcessId &&
            GetPropW(handle, snapshot.Marker) == 1 && GetWindowClass(handle) == snapshot.WindowClass;
    }

    private void ReadJournal()
    {
        try
        {
            var rows = JsonSerializer.Deserialize<HiddenWindow[]>(File.ReadAllText(journalFile));
            if (rows is null) return;

            foreach (var row in rows)
            {
                if (row?.Marker is null || !row.Marker.StartsWith(MarkerPrefix, StringComparison.Ordinal) ||
                    !Guid.TryParseExact(row.Marker.AsSpan(MarkerPrefix.Length), "N", out _) ||
                    !IsSameWindow(row))
                {
                    continue;
                }

                tracked.TryAdd((nint)row.Handle, new TrackedWindow(row));
            }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException)
        {
            // Missing, locked, or invalid recovery data must not prevent the app from opening.
        }
    }

    private bool SaveJournal()
    {
        var temporary = journalFile + ".tmp";
        try
        {
            Directory.CreateDirectory(Preferences.DataDirectory);
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, tracked.Values.Select(entry => entry.Snapshot).ToArray());
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, journalFile, overwrite: true);
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private List<Candidate> EnumerateWindows()
    {
        var handles = new List<nint>();
        EnumWindows((handle, _) =>
        {
            handles.Add(handle);
            return true;
        }, 0);

        var shell = GetShellWindow();
        var windows = new List<Candidate>();
        var pathsByProcess = new Dictionary<uint, string?>();
        foreach (var handle in handles)
        {
            if (handle == shell || !IsWindowVisible(handle) || (GetWindowLongW(handle, GwlStyle) & WsChild) != 0 ||
                (DwmGetWindowAttribute(handle, DwmwaCloaked, out var cloaked, sizeof(uint)) == 0 && cloaked != 0))
            {
                continue;
            }

            if (GetWindowThreadProcessId(handle, out var processId) == 0 || processId == Environment.ProcessId)
            {
                continue;
            }

            if (!pathsByProcess.TryGetValue(processId, out var path))
            {
                path = GetProcessPath(processId);
                pathsByProcess.Add(processId, path);
            }

            if (path is null || SystemExecutables.Contains(Path.GetFileName(path))) continue;

            var windowClass = GetWindowClass(handle);
            if (windowClass.Length == 0) continue;

            var styles = GetWindowLongW(handle, GwlExStyle);
            var owner = GetWindow(handle, GwOwner);
            var title = new StringBuilder(1024);
            GetWindowTextW(handle, title, title.Capacity);
            var main = title.Length > 0 && ((styles & WsExAppWindow) != 0 ||
                (owner == 0 && (styles & (WsExToolWindow | WsExNoActivate)) == 0));

            if (string.Equals(Path.GetFileName(path), "explorer.exe", StringComparison.OrdinalIgnoreCase))
            {
                if (main ? !IsExplorerFolder(windowClass) : !HasOwner(owner, IsExplorerFolderWindow)) continue;
            }

            if (!main && owner == 0) continue;

            var appName = GetAppName(path);
            var window = new AppWindow(handle, (int)processId, path,
                title.Length > 0 ? title.ToString() : appName, appName, false);
            windows.Add(new Candidate(window, windowClass, owner, main));
        }

        return windows;
    }

    private static bool HasOwner(nint owner, Func<nint, bool> matches)
    {
        // GW_OWNER includes owned overlapped windows that GA_ROOTOWNER can miss.
        for (var depth = 0; depth < 32 && owner != 0; depth++, owner = GetWindow(owner, GwOwner))
        {
            if (matches(owner)) return true;
        }

        return false;
    }

    private static bool IsExplorerFolderWindow(nint handle) => IsExplorerFolder(GetWindowClass(handle));

    private static bool IsExplorerFolder(string windowClass) => windowClass is "CabinetWClass" or "ExploreWClass";

    private string GetAppName(string path)
    {
        if (appNames.TryGetValue(path, out var name)) return name;

        try
        {
            name = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            name = null;
        }

        name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(path) : name;
        appNames.Add(path, name);
        return name;
    }

    private static string? GetProcessPath(uint processId)
    {
        var process = OpenProcess(QueryLimitedInformation, false, processId);
        if (process == 0) return null;

        try
        {
            var path = new StringBuilder(32768);
            var size = path.Capacity;
            return QueryFullProcessImageNameW(process, 0, path, ref size) ? path.ToString() : null;
        }
        finally
        {
            CloseHandle(process);
        }
    }

    private static string GetWindowClass(nint handle)
    {
        var windowClass = new StringBuilder(256);
        GetClassNameW(handle, windowClass, windowClass.Capacity);
        return windowClass.ToString();
    }

    private sealed record Candidate(AppWindow Window, string WindowClass, nint Owner, bool Main);

    private sealed record HiddenWindow(long Handle, int ProcessId, string Path, string Title,
        string AppName, string WindowClass, string Marker, bool Main, bool HideObserved);

    private sealed class TrackedWindow(HiddenWindow snapshot)
    {
        public HiddenWindow Snapshot { get; set; } = snapshot;
        public bool RestoreRequested { get; set; }
        public long RestorePostedAt { get; set; }
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsProc(nint window, nint parameter);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc callback, nint parameter);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowLongW(nint window, int index);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetWindowTextW(nint window, StringBuilder text, int capacity);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetClassNameW(nint window, StringBuilder text, int capacity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowAsync(nint window, int command);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetPropW(nint window, string name, nint value);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetPropW(nint window, string name);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint RemovePropW(nint window, string name);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out uint value, uint size);

    [DllImport("kernel32.dll")]
    private static extern nint OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint process, uint flags, StringBuilder path, ref int size);

    [DllImport("kernel32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint handle);
}
