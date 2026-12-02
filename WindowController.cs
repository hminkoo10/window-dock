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
    private readonly Dictionary<string, HashSet<WindowIdentity>> heldPaths = new(StringComparer.OrdinalIgnoreCase);
    private bool keepHidden;

    public WindowController()
    {
        ReadJournal();
        RestoreAll();
    }

    public bool KeepHidden
    {
        get => keepHidden;
        set
        {
            if (keepHidden == value) return;
            keepHidden = value;
            if (!value)
            {
                heldPaths.Clear();
                return;
            }

            Reconcile();
            var hiddenPaths = tracked.Values.Where(entry => !entry.RestoreRequested)
                .Select(entry => entry.Snapshot.Path).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            if (hiddenPaths.Length == 0) return;

            var visible = EnumerateWindows();
            foreach (var path in hiddenPaths)
            {
                Hold(path, visible.Where(window => !tracked.ContainsKey(window.Window.Handle)));
            }
        }
    }

    public IReadOnlyCollection<string> HeldPaths => heldPaths.Keys;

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

    public int HideForeground()
    {
        var foreground = GetForegroundWindow();
        if (foreground == 0) return 0;

        Reconcile();
        var windows = EnumerateWindows();
        var focused = windows.Find(window => window.Window.Handle == foreground);
        if (focused is null) return 0;

        var root = focused.Main ? focused : windows.Find(window => window.Main &&
            window.Window.ProcessId == focused.Window.ProcessId &&
            HasOwner(focused.Owner, handle => handle == window.Window.Handle));
        if (root is null) return 0;

        var group = windows.Where(window => window.Window.ProcessId == root.Window.ProcessId &&
            (window.Window.Handle == root.Window.Handle ||
             HasOwner(window.Owner, handle => handle == root.Window.Handle))).ToArray();
        var hidden = HideWindows(group);
        if (hidden > 0 && KeepHidden)
        {
            if (heldPaths.TryGetValue(root.Window.Path, out var exceptions))
                exceptions.ExceptWith(group.Select(window => window.Identity));
            else
                Hold(root.Window.Path, windows.Except(group));
        }
        return hidden;
    }

    public int Hide(IEnumerable<string> paths) =>
        HidePaths(paths.ToHashSet(StringComparer.OrdinalIgnoreCase), rehide: false);

    public void RehideWindows()
    {
        if (heldPaths.Count > 0)
            HidePaths(heldPaths.Keys.ToHashSet(StringComparer.OrdinalIgnoreCase), rehide: true);
    }

    private int HidePaths(HashSet<string> targets, bool rehide)
    {
        if (targets.Count == 0) return 0;

        Reconcile();
        var windows = EnumerateWindows().Where(window => targets.Contains(window.Window.Path)).ToArray();
        var roots = windows.Where(window => window.Main).Select(window => window.Window.Handle)
            .Concat(tracked.Values.Where(entry => rehide && !entry.RestoreRequested && entry.Snapshot.Main &&
                targets.Contains(entry.Snapshot.Path)).Select(entry => (nint)entry.Snapshot.Handle)).ToHashSet();

        var candidates = windows.Where(window => window.Main || HasOwner(window.Owner, roots.Contains));
        if (rehide)
        {
            var visible = windows.Select(window => window.Identity).ToHashSet();
            foreach (var exceptions in heldPaths.Values) exceptions.IntersectWith(visible);
            var exemptRoots = windows.Where(window => heldPaths[window.Window.Path].Contains(window.Identity))
                .ToDictionary(window => window.Window.Handle, window => window.Window.Path);
            candidates = candidates.Where(window => !exemptRoots.ContainsKey(window.Window.Handle) &&
                !HasOwner(window.Owner, handle => exemptRoots.TryGetValue(handle, out var path) &&
                    string.Equals(window.Window.Path, path, StringComparison.OrdinalIgnoreCase)));
        }

        var hiddenPaths = KeepHidden && !rehide ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : null;
        var hidden = HideWindows(candidates, hiddenPaths);

        if (hiddenPaths is not null)
        {
            foreach (var path in hiddenPaths) Hold(path, []);
        }
        return hidden;
    }

    private void Hold(string path, IEnumerable<Candidate> visibleExceptions)
    {
        if (string.Equals(Path.GetFileName(path), "explorer.exe", StringComparison.OrdinalIgnoreCase)) return;
        heldPaths[path] = visibleExceptions
            .Where(window => window.Main && window.Owner == 0 &&
                string.Equals(window.Window.Path, path, StringComparison.OrdinalIgnoreCase))
            .Select(window => window.Identity).ToHashSet();
    }

    private int HideWindows(IEnumerable<Candidate> candidates, HashSet<string>? hiddenPaths = null)
    {
        var additions = new List<TrackedWindow>();
        foreach (var candidate in candidates)
        {
            var app = candidate.Window;
            if (tracked.ContainsKey(app.Handle))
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
                entry.HidePostedAt = Environment.TickCount64;
                hiddenCount++;
                hiddenPaths?.Add(entry.Snapshot.Path);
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
        if (targets is null) heldPaths.Clear();
        else
        {
            foreach (var path in targets) heldPaths.Remove(path);
        }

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
        var time = Environment.TickCount64;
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

            var postedAt = entry.RestoreRequested ? entry.RestorePostedAt : entry.HidePostedAt;
            if (entry.Snapshot.HideObserved || time - postedAt >= VisibilityGraceMs)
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

    private readonly record struct WindowIdentity(nint Handle, int ProcessId, string WindowClass);

    private sealed record Candidate(AppWindow Window, string WindowClass, nint Owner, bool Main)
    {
        public WindowIdentity Identity => new(Window.Handle, Window.ProcessId, WindowClass);
    }

    private sealed record HiddenWindow(long Handle, int ProcessId, string Path, string Title,
        string AppName, string WindowClass, string Marker, bool Main, bool HideObserved);

    private sealed class TrackedWindow(HiddenWindow snapshot)
    {
        public HiddenWindow Snapshot { get; set; } = snapshot;
        public long HidePostedAt { get; set; } = Environment.TickCount64;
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
    private static extern nint GetForegroundWindow();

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
