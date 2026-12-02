using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows.Interop;

namespace WindowDock;

public sealed record Shortcut(uint Modifiers, uint Key)
{
    public const uint Alt = 1;
    public const uint Control = 2;
    public const uint Shift = 4;
    public const uint Windows = 8;

    public static Shortcut Default { get; } = new(Control | Alt, 0x48);
    public static Shortcut RestoreDefault { get; } = new(Control | Alt | Shift, 0x48);
    public static Shortcut ForegroundDefault { get; } = new(Control | Alt, 0x4A);

    public string Display
    {
        get
        {
            var parts = new List<string>(5);
            if ((Modifiers & Control) != 0) parts.Add("Ctrl");
            if ((Modifiers & Alt) != 0) parts.Add("Alt");
            if ((Modifiers & Shift) != 0) parts.Add("Shift");
            if ((Modifiers & Windows) != 0) parts.Add("Win");
            parts.Add(Key switch
            {
                >= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A => ((char)Key).ToString(),
                0x08 => "Backspace",
                0x0D => "Enter",
                0x1B => "Esc",
                0x21 => "Page Up",
                0x22 => "Page Down",
                >= 0x60 and <= 0x69 => $"Num {Key - 0x60}",
                0xBA => ";",
                0xBB => "=",
                0xBC => ",",
                0xBD => "-",
                0xBE => ".",
                0xBF => "/",
                0xC0 => "`",
                0xDB => "[",
                0xDC => "\\",
                0xDD => "]",
                0xDE => "'",
                _ => KeyInterop.KeyFromVirtualKey((int)Key).ToString()
            });
            return string.Join(" + ", parts);
        }
    }
}

public sealed class Hotkeys : IDisposable
{
    private const int HotkeyMessage = 0x0312;
    private const uint NoRepeat = 0x4000;
    private const int FirstToggleId = 2;
    private const int SecondToggleId = 3;
    private const int FirstRestoreId = 4;
    private const int SecondRestoreId = 5;
    private const int FirstForegroundId = 6;
    private const int SecondForegroundId = 7;

    private readonly HwndSource source;
    private readonly nint handle;
    private readonly Action toggle;
    private readonly Action restore;
    private readonly Action hideForeground;
    private int toggleId;
    private int restoreId;
    private int foregroundId;
    private Shortcut? toggleShortcut;
    private Shortcut? restoreShortcut;
    private Shortcut? foregroundShortcut;
    private bool disposed;

    public Hotkeys(HwndSource source, Action toggle, Action restore, Action hideForeground)
    {
        this.source = source;
        handle = source.Handle;
        this.toggle = toggle;
        this.restore = restore;
        this.hideForeground = hideForeground;
        source.AddHook(OnMessage);
    }

    public bool ToggleAvailable => toggleId != 0;
    public bool RestoreAvailable => restoreId != 0;
    public bool ForegroundAvailable => foregroundId != 0;

    public bool TrySetToggle(Shortcut shortcut) =>
        TrySet(shortcut, ref toggleId, ref toggleShortcut, FirstToggleId, SecondToggleId);

    public bool TrySetRestore(Shortcut shortcut) =>
        TrySet(shortcut, ref restoreId, ref restoreShortcut, FirstRestoreId, SecondRestoreId);

    public bool TrySetForeground(Shortcut shortcut) =>
        TrySet(shortcut, ref foregroundId, ref foregroundShortcut, FirstForegroundId, SecondForegroundId);

    private bool TrySet(Shortcut shortcut, ref int currentId, ref Shortcut? activeShortcut,
        int firstId, int secondId)
    {
        const uint ValidModifiers = Shortcut.Alt | Shortcut.Control | Shortcut.Shift | Shortcut.Windows;
        if (disposed ||
            (shortcut.Modifiers & ~ValidModifiers) != 0 ||
            (shortcut.Modifiers & (Shortcut.Control | Shortcut.Alt | Shortcut.Windows)) == 0 ||
            shortcut.Key is 0 or > 0xFE or 0x10 or 0x11 or 0x12 or 0x5B or 0x5C or 0x7B or >= 0xA0 and <= 0xA5)
        {
            return false;
        }

        if (activeShortcut == shortcut) return true;
        if (shortcut == toggleShortcut || shortcut == restoreShortcut || shortcut == foregroundShortcut) return false;

        // Keep the previous registration live until Windows accepts the replacement.
        var nextId = currentId == firstId ? secondId : firstId;
        if (!Register(nextId, shortcut)) return false;

        if (currentId != 0) UnregisterHotKey(handle, currentId);
        currentId = nextId;
        activeShortcut = shortcut;
        return true;
    }

    private bool Register(int id, Shortcut shortcut) =>
        RegisterHotKey(handle, id, shortcut.Modifiers | NoRepeat, shortcut.Key);

    private nint OnMessage(nint window, int message, nint wParam, nint lParam, ref bool handled)
    {
        if (message != HotkeyMessage) return 0;

        if (wParam == toggleId && Matches(toggleShortcut, lParam))
        {
            handled = true;
            toggle();
        }
        else if (wParam == restoreId && Matches(restoreShortcut, lParam))
        {
            handled = true;
            restore();
        }
        else if (wParam == foregroundId && Matches(foregroundShortcut, lParam))
        {
            handled = true;
            hideForeground();
        }

        return 0;
    }

    private static bool Matches(Shortcut? shortcut, nint packed)
    {
        const uint ValidModifiers = Shortcut.Alt | Shortcut.Control | Shortcut.Shift | Shortcut.Windows;
        var value = (uint)packed;
        return shortcut is not null && shortcut.Modifiers == (value & ValidModifiers) && shortcut.Key == value >> 16;
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;

        if (ToggleAvailable) UnregisterHotKey(handle, toggleId);
        if (RestoreAvailable) UnregisterHotKey(handle, restoreId);
        if (ForegroundAvailable) UnregisterHotKey(handle, foregroundId);
        toggleId = 0;
        restoreId = 0;
        foregroundId = 0;
        source.RemoveHook(OnMessage);
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(nint window, int id, uint modifiers, uint key);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(nint window, int id);
}
