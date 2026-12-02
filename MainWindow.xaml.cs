using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace WindowDock;

public partial class MainWindow : Window
{
    private enum ShortcutAction { Toggle, Restore, Foreground }

    private readonly Preferences preferences = Preferences.Load();
    private readonly StartupRegistration? startupRegistration = StartupRegistration.ForCurrentApp();
    private readonly WindowController controller = new();
    private readonly HashSet<string> selectedPaths;
    private readonly DispatcherTimer refreshTimer;
    private readonly DispatcherTimer rehideTimer;
    private readonly DispatcherTimer opacitySaveTimer;
    private readonly Dictionary<string, ImageSource?> icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly Forms.NotifyIcon tray;
    private readonly Drawing.Icon trayIcon;
    private readonly Forms.ToolStripMenuItem trayToggle;
    private readonly Forms.ToolStripMenuItem trayRestore;
    private IReadOnlyList<ProgramRow> allRows = [];
    private IReadOnlyList<ProgramRow> displayedRows = [];
    private Hotkeys? hotkeys;
    private ShortcutAction? capturing;
    private bool canExit;
    private bool refreshingStartupOption;

    public MainWindow()
    {
        InitializeComponent();
        selectedPaths = new HashSet<string>(preferences.Paths ?? [], StringComparer.OrdinalIgnoreCase);
        CloseToTray.IsChecked = preferences.CloseToTray;
        KeepHiddenApps.IsChecked = preferences.KeepHidden;
        controller.KeepHidden = preferences.KeepHidden;

        using (var iconStream = Application.GetResourceStream(new Uri("Assets/WindowDock.ico", UriKind.Relative)).Stream)
        using (var icon = new Drawing.Icon(iconStream))
        {
            trayIcon = (Drawing.Icon)icon.Clone();
        }

        var trayMenu = new Forms.ContextMenuStrip();
        trayMenu.Items.Add($"{App.DisplayName} 열기", null, (_, _) => ShowDashboard());
        trayToggle = new Forms.ToolStripMenuItem("선택 숨기기", null, (_, _) => ToggleSelected());
        trayRestore = new Forms.ToolStripMenuItem("모두 복원", null, (_, _) => RestoreAll());
        trayMenu.Items.Add(trayToggle);
        trayMenu.Items.Add(trayRestore);
        trayMenu.Items.Add(new Forms.ToolStripSeparator());
        trayMenu.Items.Add("복원하고 종료", null, (_, _) => ExitApp());
        tray = new Forms.NotifyIcon { Text = App.DisplayName, Icon = trayIcon, ContextMenuStrip = trayMenu, Visible = true };
        tray.DoubleClick += (_, _) => ShowDashboard();

        refreshTimer = new DispatcherTimer(TimeSpan.FromSeconds(3), DispatcherPriority.Background,
            (_, _) =>
            {
                if (IsVisible || allRows.Any(row => row.CanRestore)) RefreshPrograms();
            }, Dispatcher);
        rehideTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(350)
        };
        rehideTimer.Tick += (_, _) => controller.RehideWindows();
        opacitySaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        opacitySaveTimer.Tick += (_, _) =>
        {
            opacitySaveTimer.Stop();
            SavePreferences();
        };
        AppOpacity.Value = Math.Clamp(preferences.OpacityPercent, 45, 100);
        Deactivated += (_, _) => EndCapture();
        Activated += (_, _) => RefreshStartupOption();
        InitializeUpdates();
        RefreshPrograms();
    }

    private void WindowReady(object? sender, EventArgs e)
    {
        var source = (HwndSource)PresentationSource.FromVisual(this);
        hotkeys = new Hotkeys(source,
            () => InvokeShortcut(ShortcutAction.Toggle), () => InvokeShortcut(ShortcutAction.Restore),
            () => InvokeShortcut(ShortcutAction.Foreground));
        hotkeys.TrySetToggle(GetShortcut(ShortcutAction.Toggle));
        hotkeys.TrySetRestore(GetShortcut(ShortcutAction.Restore));
        hotkeys.TrySetForeground(GetShortcut(ShortcutAction.Foreground));
        UpdateShortcutLabels();
        if (!hotkeys.ToggleAvailable || !hotkeys.RestoreAvailable || !hotkeys.ForegroundAvailable)
        {
            SetStatus("등록하지 못한 단축키가 있습니다. 설정에서 바꿀 수 있습니다.", true);
            ShowShortcutError("Windows에서 등록을 거부한 조합이 있습니다. 사용할 조합을 다시 지정하세요.");
        }
    }

    private void RefreshPrograms()
    {
        var windows = controller.ListWindows();
        var byPath = windows.ToLookup(window => window.Path, StringComparer.OrdinalIgnoreCase);
        var heldPaths = controller.HeldPaths.ToHashSet(StringComparer.OrdinalIgnoreCase);
        rehideTimer.IsEnabled = heldPaths.Count > 0;
        allRows = byPath.Select(group => group.Key)
            .Concat(selectedPaths)
            .Concat(heldPaths)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => MakeRow(path, byPath[path], heldPaths.Contains(path)))
            .OrderBy(row => row.Name, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(row => row.Path, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var hidden = windows.Count(window => window.IsHidden);
        var selectedRows = allRows.Where(row => row.IsSelected).ToArray();
        var selectedHidden = selectedRows.Any(row => row.CanRestore);
        var canToggle = selectedHidden || selectedRows.Any(row => row.OpenCount > 0);
        SelectedCount.Text = $"프로그램 {selectedPaths.Count}개 선택";
        HiddenCount.Text = $"창 {hidden}개 숨김";
        ToggleButton.Content = selectedHidden ? "선택 복원" : "선택 숨기기";
        ToggleButton.IsEnabled = canToggle;
        RestoreAllButton.IsEnabled = hidden > 0 || heldPaths.Count > 0;
        trayToggle.Text = (string)ToggleButton.Content;
        trayToggle.Enabled = canToggle;
        trayRestore.Enabled = RestoreAllButton.IsEnabled;
        RenderRows();
    }

    private ProgramRow MakeRow(string path, IEnumerable<AppWindow> appWindows, bool isHeld)
    {
        var windows = appWindows.ToArray();
        var first = windows.FirstOrDefault();
        var fileName = Path.GetFileName(path);
        var titles = windows.Select(window => window.Title).Distinct().ToArray();
        var detail = first is null || first.Title.Equals(fileName, StringComparison.OrdinalIgnoreCase)
            ? fileName
            : $"{fileName}  ·  {first.Title}";
        return new ProgramRow(path, fileName, first?.AppName ?? Path.GetFileNameWithoutExtension(path), detail,
            string.Join('\n', titles), GetIcon(path), selectedPaths.Contains(path), isHeld,
            windows.Count(window => !window.IsHidden), windows.Count(window => window.IsHidden));
    }

    private ImageSource? GetIcon(string path)
    {
        if (icons.TryGetValue(path, out var cached)) return cached;
        ImageSource? result = null;
        try
        {
            using var icon = Drawing.Icon.ExtractAssociatedIcon(path);
            if (icon is not null)
            {
                var bitmap = Imaging.CreateBitmapSourceFromHIcon(icon.Handle, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
                bitmap.Freeze();
                result = bitmap;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or UnauthorizedAccessException or Win32Exception)
        {
            // A program may close or move just after its window is listed.
        }
        icons.Add(path, result);
        return result;
    }

    private void RenderRows()
    {
        var query = AppSearch.Text.Trim();
        var rows = allRows.Where(row =>
            (SelectedFilter.IsChecked != true || row.IsSelected) &&
            (HiddenFilter.IsChecked != true || row.CanRestore) &&
            (query.Length == 0 ||
             row.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase) ||
             row.Path.Contains(query, StringComparison.OrdinalIgnoreCase) ||
             row.Titles.Contains(query, StringComparison.CurrentCultureIgnoreCase))).ToArray();

        if (!displayedRows.SequenceEqual(rows))
        {
            displayedRows = rows;
            WindowTargets.ItemsSource = rows;
        }

        ResultsCount.Text = $"프로그램 {rows.Length}개";
        SearchPlaceholder.Visibility = AppSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = AppSearch.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyMessage.Visibility = rows.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        EmptyMessage.Text = query.Length > 0 ? "검색 결과가 없습니다."
            : SelectedFilter.IsChecked == true ? "선택한 프로그램이 없습니다."
            : HiddenFilter.IsChecked == true ? "숨긴 창이 없습니다."
            : "열려 있는 프로그램이 없습니다.";
    }

    private void TargetChanged(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { IsLoaded: true, DataContext: ProgramRow row } box) return;

        if (box.IsChecked == true)
        {
            if (!selectedPaths.Add(row.Path)) return;
        }
        else
        {
            if (!selectedPaths.Remove(row.Path)) return;
            controller.Restore([row.Path]);
        }

        SavePreferences();
        Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(RefreshPrograms));
    }

    private void AddProgramClick(object sender, RoutedEventArgs e)
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "프로그램 추가",
            Filter = "실행 파일 (*.exe)|*.exe",
            Multiselect = true,
            CheckFileExists = true
        };
        if (picker.ShowDialog(this) != true) return;

        selectedPaths.UnionWith(picker.FileNames);
        AppSearch.Clear();
        SelectedFilter.IsChecked = true;
        RefreshPrograms();
        if (SavePreferences()) SetStatus("프로그램을 선택했습니다.");
    }

    private void ToggleSelected()
    {
        var windows = controller.ListWindows();
        var selected = windows.Where(window => selectedPaths.Contains(window.Path)).ToArray();
        var hasHeldApp = controller.HeldPaths.Any(selectedPaths.Contains);
        if (selected.Length == 0 && !hasHeldApp)
        {
            SetStatus("열려 있는 대상 프로그램을 선택하세요.");
            return;
        }

        var restore = hasHeldApp || selected.Any(window => window.IsHidden);
        var changed = restore ? controller.Restore(selectedPaths) : controller.Hide(selectedPaths);
        RefreshPrograms();
        if (restore && changed == 0 && hasHeldApp)
            SetStatus("다시 열기 제한을 풀었습니다.");
        else if (changed == 0)
            SetStatus(restore ? "복원할 수 있는 창이 없습니다." : "숨길 수 있는 창이 없습니다.", true);
        else
            SetStatus(restore ? $"창 {changed}개 복원" : $"창 {changed}개 숨김");
    }

    private void RestoreAll()
    {
        var hasHeldApp = controller.HeldPaths.Count > 0;
        var restored = controller.RestoreAll();
        RefreshPrograms();
        var remaining = allRows.Sum(row => row.HiddenCount);
        if (remaining > 0)
            SetStatus($"창 {remaining}개를 복원하지 못했습니다.", true);
        else if (restored > 0)
            SetStatus($"창 {restored}개 복원");
        else
            SetStatus(hasHeldApp ? "다시 열기 제한을 풀었습니다." : "숨긴 창이 없습니다.");
    }

    private void RestoreProgramClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: ProgramRow row }) return;

        var restored = controller.Restore([row.Path]);
        RefreshPrograms();
        SetStatus(restored > 0 ? $"창 {restored}개 복원"
            : row.IsHeld ? "다시 열기 제한을 풀었습니다." : "복원할 수 있는 창이 없습니다.", restored == 0 && !row.IsHeld);
    }

    private void HideForeground()
    {
        var hidden = controller.HideForeground();
        RefreshPrograms();
        SetStatus(hidden > 0 ? "현재 창을 숨겼습니다." : "숨길 수 있는 현재 창이 없습니다.", hidden == 0);
    }

    private void InvokeShortcut(ShortcutAction action)
    {
        if (capturing is not null)
        {
            ApplyShortcut(GetShortcut(action));
            return;
        }

        switch (action)
        {
            case ShortcutAction.Toggle: ToggleSelected(); break;
            case ShortcutAction.Restore: RestoreAll(); break;
            case ShortcutAction.Foreground: HideForeground(); break;
        }
    }

    private Shortcut GetShortcut(ShortcutAction action) => action switch
    {
        ShortcutAction.Toggle => preferences.ToggleShortcut ?? Shortcut.Default,
        ShortcutAction.Restore => preferences.RestoreShortcut ?? Shortcut.RestoreDefault,
        ShortcutAction.Foreground => preferences.ForegroundShortcut ?? Shortcut.ForegroundDefault,
        _ => throw new ArgumentOutOfRangeException(nameof(action))
    };

    private void BeginCapture(ShortcutAction action, Button button)
    {
        capturing = action;
        ShowShortcutError(null);
        UpdateShortcutLabels();
        button.Focus();
    }

    private void EndCapture()
    {
        if (capturing is null) return;
        capturing = null;
        ShowShortcutError(null);
        UpdateShortcutLabels();
    }

    private void ShortcutFocusLost(object sender, KeyboardFocusChangedEventArgs e)
    {
        if ((capturing == ShortcutAction.Toggle && ReferenceEquals(sender, CaptureToggleButton)) ||
            (capturing == ShortcutAction.Restore && ReferenceEquals(sender, CaptureRestoreButton)) ||
            (capturing == ShortcutAction.Foreground && ReferenceEquals(sender, CaptureForegroundButton)))
        {
            EndCapture();
        }
    }

    protected override void OnPreviewKeyDown(KeyEventArgs e)
    {
        base.OnPreviewKeyDown(e);
        if (capturing is null) return;
        e.Handled = true;
        if (e.IsRepeat) return;

        var key = e.Key == Key.System ? e.SystemKey : e.Key == Key.ImeProcessed ? e.ImeProcessedKey : e.Key;
        var modifiers = (uint)Keyboard.Modifiers;
        if (key == Key.Escape && modifiers == 0)
        {
            EndCapture();
            return;
        }
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt or Key.LeftShift or Key.RightShift or Key.LWin or Key.RWin)
            return;
        if ((modifiers & (Shortcut.Control | Shortcut.Alt | Shortcut.Windows)) == 0)
        {
            ShowShortcutError("Ctrl, Alt, Win 중 하나를 포함하세요.");
            return;
        }

        ApplyShortcut(new Shortcut(modifiers, (uint)KeyInterop.VirtualKeyFromKey(key)));
    }

    private void ApplyShortcut(Shortcut shortcut)
    {
        if (hotkeys is null || capturing is not ShortcutAction action) return;
        var registered = action switch
        {
            ShortcutAction.Toggle => hotkeys.TrySetToggle(shortcut),
            ShortcutAction.Restore => hotkeys.TrySetRestore(shortcut),
            ShortcutAction.Foreground => hotkeys.TrySetForeground(shortcut),
            _ => false
        };
        if (!registered)
        {
            ShowShortcutError("사용 중이거나 예약된 조합입니다. 다른 키를 누르세요.");
            return;
        }

        switch (action)
        {
            case ShortcutAction.Toggle: preferences.ToggleShortcut = shortcut; break;
            case ShortcutAction.Restore: preferences.RestoreShortcut = shortcut; break;
            case ShortcutAction.Foreground: preferences.ForegroundShortcut = shortcut; break;
        }

        EndCapture();
        if (SavePreferences()) SetStatus($"단축키 저장 · {shortcut.Display}");
    }

    private void UpdateShortcutLabels()
    {
        var toggleAvailable = hotkeys?.ToggleAvailable == true;
        var toggleText = GetShortcut(ShortcutAction.Toggle).Display;
        CaptureToggleButton.Content = ShortcutLabel(ShortcutAction.Toggle, toggleAvailable, toggleText);
        CaptureRestoreButton.Content = ShortcutLabel(ShortcutAction.Restore, hotkeys?.RestoreAvailable == true, GetShortcut(ShortcutAction.Restore).Display);
        CaptureForegroundButton.Content = ShortcutLabel(ShortcutAction.Foreground, hotkeys?.ForegroundAvailable == true, GetShortcut(ShortcutAction.Foreground).Display);
        SidebarShortcut.Text = toggleAvailable ? toggleText : "설정에서 지정";
    }

    private string ShortcutLabel(ShortcutAction action, bool available, string text) =>
        capturing == action ? "키 조합 누르기…" : available ? text : $"{text}  ·  충돌";

    private void ShowShortcutError(string? message)
    {
        ShortcutError.Text = message;
        ShortcutError.Visibility = message is null ? Visibility.Collapsed : Visibility.Visible;
    }

    private bool SavePreferences()
    {
        preferences.Paths = selectedPaths.Order(StringComparer.OrdinalIgnoreCase).ToList();
        if (preferences.Save()) return true;
        SetStatus("설정을 파일에 저장하지 못했습니다.", true);
        return false;
    }

    private void SetStatus(string text, bool warning = false)
    {
        StatusText.Text = text;
        StatusDot.Fill = warning ? Brushes.Peru : (Brush)FindResource("Accent");
    }

    private void OpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        var percent = (int)Math.Round(e.NewValue);
        if (DashboardSurface is not null) DashboardSurface.Opacity = percent / 100.0;
        if (AppOpacityValue is not null) AppOpacityValue.Text = $"불투명도 {percent}%";
        if (!IsLoaded || percent == preferences.OpacityPercent) return;

        preferences.OpacityPercent = percent;
        opacitySaveTimer.Stop();
        opacitySaveTimer.Start();
    }

    public void ShowDashboard()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        RefreshPrograms();
        Activate();
    }

    private void WindowClosing(object? sender, CancelEventArgs e)
    {
        if (!canExit && preferences.CloseToTray)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        refreshTimer.Stop();
        rehideTimer.Stop();
        if (opacitySaveTimer.IsEnabled)
        {
            opacitySaveTimer.Stop();
            SavePreferences();
        }
        controller.RestoreAll();
        ScheduleUpdateOnClose();
        hotkeys?.Dispose();
        tray.Visible = false;
        tray.ContextMenuStrip?.Dispose();
        tray.Dispose();
        trayIcon.Dispose();
    }

    private void ExitApp()
    {
        canExit = true;
        Close();
    }

    private void CloseToTrayClick(object sender, RoutedEventArgs e)
    {
        preferences.CloseToTray = CloseToTray.IsChecked == true;
        SavePreferences();
    }

    private void KeepHiddenAppsChanged(object sender, RoutedEventArgs e)
    {
        if (KeepHiddenApps is not { IsLoaded: true }) return;

        preferences.KeepHidden = KeepHiddenApps.IsChecked == true;
        controller.KeepHidden = preferences.KeepHidden;
        RefreshPrograms();
        SavePreferences();
    }

    private void RefreshStartupOption()
    {
        StartupOnLogin.IsEnabled = startupRegistration is not null;
        if (startupRegistration is null) return;

        refreshingStartupOption = true;
        try
        {
            StartupOnLogin.IsChecked = startupRegistration.IsEnabled();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or Win32Exception)
        {
            StartupOnLogin.IsChecked = false;
            StartupOnLogin.IsEnabled = false;
            SetStatus("자동 실행 상태를 확인하지 못했습니다.", true);
        }
        finally
        {
            refreshingStartupOption = false;
        }
    }

    private void StartupOnLoginChanged(object sender, RoutedEventArgs e)
    {
        if (refreshingStartupOption || startupRegistration is null || !StartupOnLogin.IsLoaded) return;
        var enabled = StartupOnLogin.IsChecked == true;
        try
        {
            startupRegistration.SetEnabled(enabled);
            SetStatus(enabled ? "로그인 자동 실행을 켰습니다." : "로그인 자동 실행을 껐습니다.");
        }
        catch (InvalidOperationException)
        {
            SetStatus("같은 이름의 다른 시작프로그램 바로가기가 있습니다.", true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or COMException or Win32Exception)
        {
            SetStatus("로그인 자동 실행 설정을 변경하지 못했습니다.", true);
        }

        RefreshStartupOption();
    }

    private void ShowWindowsClick(object sender, RoutedEventArgs e)
    {
        EndCapture();
        SettingsPage.Visibility = Visibility.Collapsed;
        WindowsPage.Visibility = Visibility.Visible;
        RefreshPrograms();
    }

    private void ShowSettingsClick(object sender, RoutedEventArgs e)
    {
        RefreshStartupOption();
        SettingsPage.Visibility = Visibility.Visible;
        WindowsPage.Visibility = Visibility.Collapsed;
    }

    private void SearchChanged(object sender, TextChangedEventArgs e)
    {
        if (WindowTargets is not null) RenderRows();
    }

    private void ClearSearchClick(object sender, RoutedEventArgs e)
    {
        AppSearch.Clear();
        AppSearch.Focus();
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => RefreshPrograms();
    private void FilterClick(object sender, RoutedEventArgs e) => RenderRows();
    private void ToggleClick(object sender, RoutedEventArgs e) => ToggleSelected();
    private void RestoreAllClick(object sender, RoutedEventArgs e) => RestoreAll();
    private void CaptureToggleClick(object sender, RoutedEventArgs e) => BeginCapture(ShortcutAction.Toggle, CaptureToggleButton);
    private void CaptureRestoreClick(object sender, RoutedEventArgs e) => BeginCapture(ShortcutAction.Restore, CaptureRestoreButton);
    private void CaptureForegroundClick(object sender, RoutedEventArgs e) => BeginCapture(ShortcutAction.Foreground, CaptureForegroundButton);
    private void MinimizeClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeClick(object sender, RoutedEventArgs e) =>
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    private void CloseClick(object sender, RoutedEventArgs e) => Close();
    private void SendToTrayClick(object sender, RoutedEventArgs e) => Hide();
    private void ExitClick(object sender, RoutedEventArgs e) => ExitApp();

    private sealed record ProgramRow(string Path, string FileName, string Name, string Detail, string Titles,
        ImageSource? Icon, bool IsSelected, bool IsHeld, int OpenCount, int HiddenCount)
    {
        public bool CanRestore => IsHeld || HiddenCount > 0;
        public Visibility RestoreVisibility => CanRestore ? Visibility.Visible : Visibility.Collapsed;
        public Visibility FallbackIconVisibility => Icon is null ? Visibility.Visible : Visibility.Collapsed;
        public string StateText => (OpenCount, HiddenCount) switch
        {
            (0, 0) when IsHeld => "다시 열기 제한",
            (0, 0) => "실행 안 됨",
            (0, > 0) => $"숨김 {HiddenCount}",
            (_, > 0) => $"열림 {OpenCount}  ·  숨김 {HiddenCount}",
            _ => $"열림 {OpenCount}"
        };
        public string StateBackground => CanRestore ? "#DFF2E6" : "#EEF3EF";
        public string StateForeground => CanRestore ? "#256747" : "#52675C";
    }

}
