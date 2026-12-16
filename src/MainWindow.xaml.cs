using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using XNvoid.Core;

namespace XNvoid;

public partial class MainWindow : Window
{
    private const int HOTKEY_SUMMON_CONSOLE = 0x9101;  // Alt + V
    private const int HOTKEY_HIDE_FOREGROUND = 0x9102; // Alt + Shift + H
    private const int HOTKEY_TOGGLE_GHOST = 0x9103;    // Alt + Shift + G
    private const int HOTKEY_PANIC_TOGGLE = 0x9104;    // Alt + Shift + R

    // Semantic Card Surfaces & Accent Bars (High-contrast distinct color zoning!)
    private static readonly SolidColorBrush SurfaceProtected = FrozenBrush("#F0FDF4");
    private static readonly SolidColorBrush BorderProtected = FrozenBrush("#6EE7B7");
    private static readonly SolidColorBrush BarProtected = FrozenBrush("#10B981");

    private static readonly SolidColorBrush SurfaceOffline = FrozenBrush("#EEF2FF");
    private static readonly SolidColorBrush BorderOffline = FrozenBrush("#A5B4FC");
    private static readonly SolidColorBrush BarOffline = FrozenBrush("#6366F1");

    private static readonly SolidColorBrush SurfaceWarning = FrozenBrush("#FFFBEB");
    private static readonly SolidColorBrush BorderWarning = FrozenBrush("#FCD34D");
    private static readonly SolidColorBrush BarWarning = FrozenBrush("#F59E0B");

    private static readonly SolidColorBrush SurfaceVisible = FrozenBrush("#FFFFFF");
    private static readonly SolidColorBrush BorderVisible = FrozenBrush("#D5DFEC");
    private static readonly SolidColorBrush BarVisible = FrozenBrush("#CBD5E1");

    // Status Pill Palette (High contrast on light cards)
    private static readonly SolidColorBrush PillEmeraldFg = FrozenBrush("#065F46");
    private static readonly SolidColorBrush PillEmeraldBg = FrozenBrush("#D1FAE5");
    private static readonly SolidColorBrush PillEmeraldBd = FrozenBrush("#6EE7B7");

    private static readonly SolidColorBrush PillIndigoFg = FrozenBrush("#3730A3");
    private static readonly SolidColorBrush PillIndigoBg = FrozenBrush("#E0E7FF");
    private static readonly SolidColorBrush PillIndigoBd = FrozenBrush("#A5B4FC");

    private static readonly SolidColorBrush PillAmberFg = FrozenBrush("#92400E");
    private static readonly SolidColorBrush PillAmberBg = FrozenBrush("#FEF3C7");
    private static readonly SolidColorBrush PillAmberBd = FrozenBrush("#FCD34D");

    private static readonly SolidColorBrush PillSlateFg = FrozenBrush("#475569");
    private static readonly SolidColorBrush PillSlateBg = FrozenBrush("#F1F5F9");
    private static readonly SolidColorBrush PillSlateBd = FrozenBrush("#CBD5E1");

    private static readonly SolidColorBrush DotEmerald = FrozenBrush("#10B981");
    private static readonly SolidColorBrush DotCyan = FrozenBrush("#22D3EE");
    private static readonly SolidColorBrush DotAmber = FrozenBrush("#F59E0B");

    private readonly StealthController _controller;
    private readonly SelfTrayIcon _selfTray = new();
    private readonly ObservableCollection<AppCardViewModel> _cards = [];
    private readonly Dictionary<string, ImageSource?> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _expandedPaths = new(StringComparer.OrdinalIgnoreCase);

    private readonly DispatcherTimer _uiRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(1100) };
    private readonly DispatcherTimer _mirrorTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };

    private nint _hwnd;
    private uint _wmTaskbarCreated;
    private bool _mirrorDrawerOpen = true;
    private bool _syncingUi;
    private bool _refreshInFlight;
    private bool _refreshQueued;
    private bool _isExiting;

    public BitmapSource? CurrentMirrorBitmap => ImgMirror.Source as BitmapSource;
    public bool HasLiveMirrorFrame => ImgMirror.Source != null;

    public MainWindow(StealthController controller)
    {
        _controller = controller;
        InitializeComponent();
        AppListControl.ItemsSource = _cards;

        SourceInitialized += OnWindowSourceInitialized;
        Loaded += OnWindowLoaded;
        Closed += OnWindowClosed;

        _controller.StateChanged += () =>
        {
            if (!_isExiting)
            {
                Dispatcher.BeginInvoke(DispatcherPriority.Background, TriggerRefreshApps);
            }
        };

        _uiRefreshTimer.Tick += (_, _) => TriggerRefreshApps();
        _mirrorTimer.Tick += (_, _) => CaptureMirrorTick();
    }

    private static SolidColorBrush FrozenBrush(string hex)
    {
        var b = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
        b.Freeze();
        return b;
    }

    // ========================================================================
    // Window Lifecycle, Win32 Hook, Self-Tray & Global Hotkeys
    // ========================================================================
    private void OnWindowSourceInitialized(object? sender, EventArgs e)
    {
        _hwnd = new WindowInteropHelper(this).Handle;
        _wmTaskbarCreated = NativeMethods.RegisterWindowMessage("TaskbarCreated");

        if (PresentationSource.FromVisual(this) is HwndSource src)
        {
            src.AddHook(WndProc);
        }

        _controller.RegisterSelfWindow(_hwnd, isPrimaryMainWindow: true);
        _controller.Start();

        _selfTray.Attach(_hwnd, _controller.SelfExePath);
        _selfTray.LeftClicked += SummonSelf;
        _selfTray.RightClicked += SummonSelf;
        SyncHeaderFromSettings();

        RegisterGlobalHotkeys();
    }

    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        LoadMonitors();
        CaptureMirrorTick();
        TriggerRefreshApps();
        _uiRefreshTimer.Start();
        _mirrorTimer.Start();
    }

    private void OnWindowClosed(object? sender, EventArgs e)
    {
        _isExiting = true;
        _uiRefreshTimer.Stop();
        _mirrorTimer.Stop();
        UnregisterGlobalHotkeys();
        _selfTray.Dispose();
    }

    private void RegisterGlobalHotkeys()
    {
        if (_hwnd == 0) return;
        uint noRep = NativeMethods.MOD_NOREPEAT;
        _ = NativeMethods.RegisterHotKey(_hwnd, HOTKEY_SUMMON_CONSOLE, NativeMethods.MOD_ALT | noRep, 'V') ||
            NativeMethods.RegisterHotKey(_hwnd, HOTKEY_SUMMON_CONSOLE, NativeMethods.MOD_CONTROL | NativeMethods.MOD_ALT | noRep, 'V');
        _ = NativeMethods.RegisterHotKey(_hwnd, HOTKEY_HIDE_FOREGROUND, NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | noRep, 'H');
        _ = NativeMethods.RegisterHotKey(_hwnd, HOTKEY_TOGGLE_GHOST, NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | noRep, 'G');
        _ = NativeMethods.RegisterHotKey(_hwnd, HOTKEY_PANIC_TOGGLE, NativeMethods.MOD_ALT | NativeMethods.MOD_SHIFT | noRep, 'R');
    }

    private void UnregisterGlobalHotkeys()
    {
        if (_hwnd == 0) return;
        NativeMethods.UnregisterHotKey(_hwnd, HOTKEY_SUMMON_CONSOLE);
        NativeMethods.UnregisterHotKey(_hwnd, HOTKEY_HIDE_FOREGROUND);
        NativeMethods.UnregisterHotKey(_hwnd, HOTKEY_TOGGLE_GHOST);
        NativeMethods.UnregisterHotKey(_hwnd, HOTKEY_PANIC_TOGGLE);
    }

    private nint WndProc(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg == SelfTrayIcon.WM_TRAY_CALLBACK)
        {
            _selfTray.ProcessWindowMessage(msg, lParam);
            handled = true;
            return 0;
        }

        if (_wmTaskbarCreated != 0 && msg == _wmTaskbarCreated)
        {
            _controller.HandleExplorerRestarted();
            SyncHeaderFromSettings();
            return 0;
        }

        if (msg == NativeMethods.WM_HOTKEY)
        {
            int id = (int)wParam;
            switch (id)
            {
                case HOTKEY_SUMMON_CONSOLE:
                    if (IsVisible && WindowState != WindowState.Minimized && IsActive)
                        HideConsoleToBackground();
                    else
                        SummonSelf();
                    handled = true;
                    break;
                case HOTKEY_HIDE_FOREGROUND:
                    _controller.ToggleForegroundAppStealth();
                    TriggerRefreshApps();
                    handled = true;
                    break;
                case HOTKEY_TOGGLE_GHOST:
                    _controller.ToggleAllGhostClickThrough();
                    TriggerRefreshApps();
                    handled = true;
                    break;
                case HOTKEY_PANIC_TOGGLE:
                    var snap = _controller.GetSettingsSnapshot();
                    _controller.SetMasterStealth(!snap.MasterStealthEnabled);
                    SyncHeaderFromSettings();
                    TriggerRefreshApps();
                    handled = true;
                    break;
            }
        }
        return 0;
    }

    public void SummonSelf()
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        _controller.ApplySelfStealthSettings();
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
        _uiRefreshTimer.Start();
        if (_mirrorDrawerOpen && ChkLiveMirror.IsChecked == true) _mirrorTimer.Start();
        TriggerRefreshApps();
    }

    private void HideConsoleToBackground()
    {
        _mirrorTimer.Stop();
        Hide();
    }

    // ========================================================================
    // Header & Global Controls
    // ========================================================================
    private void SyncHeaderFromSettings()
    {
        _syncingUi = true;
        try
        {
            var s = _controller.GetSettingsSnapshot();
            ChkMasterStealth.IsChecked = s.MasterStealthEnabled;
            ChkSelfCapture.IsChecked = s.SelfCaptureExcluded;
            ChkSelfShell.IsChecked = s.SelfHideFromTaskbarAndSwitcher;
            ChkSelfTray.IsChecked = s.SelfHideTrayIcon;

            bool selfProtected = s.MasterStealthEnabled && s.SelfCaptureExcluded;
            SelfStatusDot.Fill = selfProtected ? DotCyan : DotAmber;
            TxtStep3SelfState.Text = selfProtected
                ? (s.SelfHideFromTaskbarAndSwitcher ? "本台已全隐" : "本台已隐形")
                : "本台当前可见";

            _selfTray.SetVisible(!s.SelfHideTrayIcon || !s.MasterStealthEnabled);
        }
        finally
        {
            _syncingUi = false;
        }
    }

    private void OnMasterStealthChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        _controller.SetMasterStealth(ChkMasterStealth.IsChecked == true);
        SyncHeaderFromSettings();
        TriggerRefreshApps();
    }

    private void OnSelfOptionsChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingUi) return;
        bool selfCap = ChkSelfCapture.IsChecked == true;
        bool selfShell = ChkSelfShell.IsChecked == true;
        bool selfTray = ChkSelfTray.IsChecked == true;
        _controller.UpdateGlobalOptions(s =>
        {
            s.SelfCaptureExcluded = selfCap;
            s.SelfHideFromTaskbarAndSwitcher = selfShell;
            s.SelfHideTrayIcon = selfTray;
        });
        SyncHeaderFromSettings();
        TriggerRefreshApps();
    }

    private void OnHideToStealthClick(object sender, RoutedEventArgs e) => HideConsoleToBackground();

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        RootFrame.CornerRadius = new CornerRadius(WindowState == WindowState.Maximized ? 0 : 10);
    }

    private void OnExitAppClick(object sender, RoutedEventArgs e) => Close();

    private void OnElevateClick(object sender, RoutedEventArgs e)
    {
        try
        {
            string exe = _controller.SelfExePath;
            if (string.IsNullOrEmpty(exe) || !File.Exists(exe)) return;

            var psi = new ProcessStartInfo(exe)
            {
                UseShellExecute = true,
                Verb = "runas"
            };
            _isExiting = true;
            _uiRefreshTimer.Stop();
            _mirrorTimer.Stop();
            UnregisterGlobalHotkeys();
            _selfTray.Dispose();
            _controller.ShutdownAndRestoreAsync().GetAwaiter().GetResult();
            Process.Start(psi);
            Application.Current.Shutdown(0);
        }
        catch
        {
            _isExiting = false;
            Application.Current.ShutdownMode = ShutdownMode.OnMainWindowClose;
        }
    }

    private void OnAddOfflineRuleClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "选择需要录屏自动隐身的应用程序 (.exe)",
            Filter = "Windows 应用程序 (*.exe)|*.exe",
            CheckFileExists = true
        };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrWhiteSpace(dlg.FileName))
        {
            _controller.SetAppStealth(dlg.FileName, enabled: true);
            TriggerRefreshApps();
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.F5)
        {
            TriggerRefreshApps();
            e.Handled = true;
        }
        else if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
        {
            BoxSearch.Focus();
            BoxSearch.SelectAll();
            e.Handled = true;
        }
    }

    // ========================================================================
    // App List Scanning, Filtering & In-Place Diff Synchronization
    // ========================================================================
    private void OnFilterTabChanged(object sender, RoutedEventArgs e)
    {
        if (IsLoaded) TriggerRefreshApps();
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        TxtSearchHint.Visibility = string.IsNullOrEmpty(BoxSearch.Text) ? Visibility.Visible : Visibility.Collapsed;
        TriggerRefreshApps();
    }

    private void OnManualRefreshClick(object sender, RoutedEventArgs e) => TriggerRefreshApps();

    private async void TriggerRefreshApps()
    {
        if (_isExiting) return;
        if (_refreshInFlight)
        {
            _refreshQueued = true;
            return;
        }

        _refreshInFlight = true;
        try
        {
            var snapshots = await Task.Run(() => _controller.ScanDesktopApps());
            if (_isExiting) return;

            var missingIconPaths = snapshots
                .Select(s => s.ExePath)
                .Where(p => !string.IsNullOrEmpty(p) && !_iconCache.ContainsKey(p) && File.Exists(p))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (missingIconPaths.Length > 0)
            {
                var loaded = await Task.Run(() =>
                    missingIconPaths.Select(p => (Path: p, Icon: ExtractExeIcon(p))).ToArray());
                foreach (var (path, icon) in loaded)
                    _iconCache[path] = icon;
            }

            ApplySnapshotsToUi(snapshots);
        }
        catch { }
        finally
        {
            _refreshInFlight = false;
            if (_refreshQueued && !_isExiting)
            {
                _refreshQueued = false;
                TriggerRefreshApps();
            }
        }
    }

    private void ApplySnapshotsToUi(AppGroupSnapshot[] all)
    {
        SyncHeaderFromSettings();

        var nonSelf = all.Where(a => !a.IsSelf).ToArray();
        int hiddenCount = nonSelf.Count(a => a.IsRuleActive || a.Windows.Any(w => w.SingleWindowTargeted));
        int runningCount = nonSelf.Count(a => a.IsRunning);

        TabAll.Content = $"全部 ({nonSelf.Length})";
        TabHidden.Content = $"🛡️ 隐身保护中 ({hiddenCount})";
        TabRunning.Content = $"运行中 ({runningCount})";
        TxtStep1Count.Text = $"保护中 {hiddenCount} 项";

        bool anyAdminBlocked = nonSelf.Any(a => a.IsElevated) && !_controller.IsSelfElevated;
        BtnElevate.Visibility = anyAdminBlocked ? Visibility.Visible : Visibility.Collapsed;

        string query = BoxSearch.Text.Trim();
        bool onlyHidden = TabHidden.IsChecked == true;
        bool onlyRunning = TabRunning.IsChecked == true;

        var filtered = nonSelf.Where(g =>
        {
            if (onlyHidden && !(g.IsRuleActive || g.Windows.Any(w => w.SingleWindowTargeted)))
                return false;
            if (onlyRunning && !g.IsRunning)
                return false;
            if (!string.IsNullOrEmpty(query))
            {
                bool match = g.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             g.ExeName.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             g.ExePath.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                             g.Windows.Any(w => w.Title.Contains(query, StringComparison.OrdinalIgnoreCase));
                if (!match) return false;
            }
            return true;
        }).ToArray();

        EmptyStatePanel.Visibility = filtered.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        var existingByPath = _cards.ToDictionary(c => c.ExePath, StringComparer.OrdinalIgnoreCase);
        var desiredPaths = new HashSet<string>(filtered.Select(f => f.ExePath), StringComparer.OrdinalIgnoreCase);

        for (int i = _cards.Count - 1; i >= 0; i--)
        {
            if (!desiredPaths.Contains(_cards[i].ExePath))
                _cards.RemoveAt(i);
        }

        for (int targetIdx = 0; targetIdx < filtered.Length; targetIdx++)
        {
            var snap = filtered[targetIdx];
            _iconCache.TryGetValue(snap.ExePath, out ImageSource? icon);
            bool isExpanded = _expandedPaths.Contains(snap.ExePath);

            if (existingByPath.TryGetValue(snap.ExePath, out var vm))
            {
                vm.UpdateFrom(snap, icon, isExpanded);
                int curIdx = _cards.IndexOf(vm);
                if (curIdx != targetIdx && curIdx >= 0)
                    _cards.Move(curIdx, targetIdx);
            }
            else
            {
                var created = new AppCardViewModel(snap, icon, isExpanded);
                _cards.Insert(targetIdx, created);
            }
        }

        int totalProtectedWins = nonSelf.Sum(g => g.ProtectedWindowCount);
        var settings = _controller.GetSettingsSnapshot();
        FooterDot.Fill = settings.MasterStealthEnabled ? DotEmerald : DotAmber;
        TxtFooterSummary.Text = settings.MasterStealthEnabled
            ? $"守护中：已抹除 {hiddenCount} 个应用 / {totalProtectedWins} 个窗口  ·  退出自动还原"
            : "总开关已暂停：所有应用当前在录屏中均正常可见";
    }

    private static ImageSource? ExtractExeIcon(string path)
    {
        if (NativeMethods.SHGetFileInfo(path, 0, out var shfi, (uint)Marshal.SizeOf<NativeMethods.SHFILEINFO>(), 0x0100) == 0 ||
            shfi.hIcon == 0)
            return null;
        try
        {
            var bmp = Imaging.CreateBitmapSourceFromHIcon(shfi.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromWidthAndHeight(32, 32));
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
        finally { NativeMethods.DestroyIcon(shfi.hIcon); }
    }

    // ========================================================================
    // Card User Interaction Handlers
    // ========================================================================
    private void OnAppStealthToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        bool want = !vm.IsStealthChecked;
        _controller.SetAppStealth(vm.ExePath, want, vm.DisplayName);
        TriggerRefreshApps();
    }

    private async void OnSummonAppClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AppCardViewModel vm) return;
        await _controller.SummonAppWindowsAsync(vm.ExePath);
    }

    private void OnToggleExpandCardClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AppCardViewModel vm) return;
        if (_expandedPaths.Contains(vm.ExePath))
        {
            _expandedPaths.Remove(vm.ExePath);
            vm.SetExpanded(false);
        }
        else
        {
            _expandedPaths.Add(vm.ExePath);
            vm.SetExpanded(true);
        }
    }

    private void OnRuleSubOptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        string label = cb.Content?.ToString() ?? "";
        _controller.UpdateAppRule(vm.ExePath, r =>
        {
            if (label.Contains("任务栏")) r.HideTaskbar = cb.IsChecked == true;
            else if (label.Contains("Alt+Tab")) r.HideSwitcher = cb.IsChecked == true;
            else if (label.Contains("托盘")) r.HideTray = cb.IsChecked == true;
            else if (label.Contains("子程序")) r.IncludeFolderCompanions = cb.IsChecked == true;
            else if (label.Contains("静音")) r.MuteAudio = cb.IsChecked == true;
        });
        TriggerRefreshApps();
    }

    private void OnGhostOptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        bool isClickThruBox = cb.ToolTip != null;
        _controller.UpdateAppRule(vm.ExePath, r =>
        {
            r.Enabled = true;
            if (isClickThruBox)
            {
                r.GhostClickThrough = cb.IsChecked == true;
                if (r.GhostClickThrough) r.GhostEnabled = true;
            }
            else
            {
                r.GhostEnabled = cb.IsChecked == true;
                if (!r.GhostEnabled) r.GhostClickThrough = false;
            }
        });
        TriggerRefreshApps();
    }

    private void OnGhostOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider sl || sl.Tag is not AppCardViewModel vm || vm.IsUpdating) return;
        byte val = (byte)Math.Clamp((int)Math.Round(e.NewValue), 65, 255);
        _controller.UpdateAppRule(vm.ExePath, r =>
        {
            r.GhostOpacity = val;
        });
    }

    private void OnSingleWindowToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not WindowRowViewModel row) return;
        _controller.SetSingleWindowStealth(row.Handle, !row.IsSingleTargeted);
        TriggerRefreshApps();
    }

    private void OnRemoveOfflineRuleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not AppCardViewModel vm) return;
        _expandedPaths.Remove(vm.ExePath);
        _controller.RemoveOfflineRule(vm.ExePath);
        TriggerRefreshApps();
    }

    // ========================================================================
    // Live Recorder View Verification Mirror
    // ========================================================================
    private void LoadMonitors()
    {
        var mons = ScreenMirrorService.GetMonitors();
        CmbMonitors.ItemsSource = mons;
        if (mons.Length > 0) CmbMonitors.SelectedIndex = 0;
    }

    private void OnRefreshMonitorsClick(object sender, RoutedEventArgs e)
    {
        LoadMonitors();
        CaptureMirrorTick();
    }

    private void OnMonitorSelectionChanged(object sender, SelectionChangedEventArgs e) => CaptureMirrorTick();

    private void OnToggleMirrorClick(object sender, RoutedEventArgs e)
    {
        _mirrorDrawerOpen = !_mirrorDrawerOpen;
        MirrorPanel.Visibility = _mirrorDrawerOpen ? Visibility.Visible : Visibility.Collapsed;
        ColMirror.Width = _mirrorDrawerOpen ? new GridLength(415) : new GridLength(0);
        TxtToggleMirror.Text = _mirrorDrawerOpen ? "📺 收起实况监视器" : "📺 展开实况监视器";

        if (_mirrorDrawerOpen && ChkLiveMirror.IsChecked == true)
        {
            _mirrorTimer.Start();
            CaptureMirrorTick();
        }
        else
        {
            _mirrorTimer.Stop();
        }
    }

    private void OnLiveMirrorToggleChanged(object sender, RoutedEventArgs e)
    {
        bool live = ChkLiveMirror.IsChecked == true;
        MirrorRecDot.Fill = live ? DotEmerald : DotAmber;
        TxtMirrorOverlay.Text = live ? "LIVE · DWM 真实录屏输出" : "已暂停实时采样";
        if (live && _mirrorDrawerOpen)
        {
            _mirrorTimer.Start();
            CaptureMirrorTick();
        }
        else
        {
            _mirrorTimer.Stop();
        }
    }

    private void CaptureMirrorTick()
    {
        if (!_mirrorDrawerOpen || WindowState == WindowState.Minimized || ChkLiveMirror.IsChecked != true)
            return;
        if (CmbMonitors.SelectedItem is not MonitorDescriptor mon)
            return;

        var bmp = ScreenMirrorService.CapturePreview(mon.Bounds, maxPreviewWidth: 800);
        if (bmp != null)
        {
            ImgMirror.Source = bmp;
            TxtMirrorOverlay.Text = $"LIVE · {mon.Bounds.Width}×{mon.Bounds.Height} 录屏输出";
        }
    }

    // ========================================================================
    // ViewModels for Color-Layered Self-Explanatory Cards
    // ========================================================================
    internal sealed class WindowRowViewModel
    {
        public nint Handle { get; }
        public string Title { get; }
        public string TechDetail { get; }
        public string VerifyText { get; }
        public Brush VerifyFg { get; }
        public Brush VerifyBg { get; }
        public bool IsSingleTargeted { get; }
        public bool CanToggleSingleWindow { get; }

        public WindowRowViewModel(WindowSnapshot w, bool wholeAppRuleActive)
        {
            Handle = w.Handle;
            Title = w.Title;
            TechDetail = $"句柄 0x{w.Handle:X}  ·  PID {w.RealPid}  ·  {(w.IsMinimized ? "已最小化" : "桌面显示中")}";
            IsSingleTargeted = w.SingleWindowTargeted;
            CanToggleSingleWindow = !wholeAppRuleActive;

            if (w.ExcludedFromCapture)
            {
                VerifyText = w.HiddenFromAltTab ? "✓ 录屏+任务栏已抹除" : "✓ 录屏画面已抹除";
                VerifyFg = PillEmeraldFg;
                VerifyBg = PillEmeraldBg;
            }
            else
            {
                VerifyText = "录屏中可见";
                VerifyFg = PillSlateFg;
                VerifyBg = PillSlateBg;
            }
        }
    }

    internal sealed class AppCardViewModel : INotifyPropertyChanged
    {
        private AppGroupSnapshot _snap;
        private ImageSource? _icon;
        private bool _isExpanded;
        public bool IsUpdating { get; private set; }

        public event PropertyChangedEventHandler? PropertyChanged;

        public AppCardViewModel(AppGroupSnapshot snap, ImageSource? icon, bool isExpanded)
        {
            _snap = snap;
            _icon = icon;
            _isExpanded = isExpanded;
        }

        public void UpdateFrom(AppGroupSnapshot snap, ImageSource? icon, bool isExpanded)
        {
            IsUpdating = true;
            try
            {
                _snap = snap;
                _icon = icon;
                _isExpanded = isExpanded;
                NotifyAll();
            }
            finally
            {
                IsUpdating = false;
            }
        }

        public void SetExpanded(bool expanded)
        {
            _isExpanded = expanded;
            OnPropertyChanged(nameof(DrawerVisibility));
            OnPropertyChanged(nameof(ExpandButtonLabel));
        }

        public string ExePath => _snap.ExePath;
        public string DisplayName => _snap.DisplayName;
        public string Monogram => string.IsNullOrEmpty(_snap.DisplayName) ? "A" : _snap.DisplayName[..1].ToUpperInvariant();
        public ImageSource? Icon => _icon;
        public Visibility FallbackIconVisibility => _icon == null ? Visibility.Visible : Visibility.Collapsed;

        public string ArchTag => _snap.Is32Bit ? "32位 x86" : "64位 x64";
        public Visibility ArchTagVisibility => _snap.IsRunning ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AdminTagVisibility => _snap.IsElevated ? Visibility.Visible : Visibility.Collapsed;

        public bool IsStealthChecked => _snap.Rule?.Enabled == true;
        public bool CanTogglePrimary => !_snap.IsSelf;

        public string Subtitle
        {
            get
            {
                string winPart = !_snap.IsRunning
                    ? "尚未启动 — 打开瞬间第 0 帧自动隐身"
                    : _snap.TotalWindowCount == 0
                        ? "后台或托盘驻留中（新开窗口即时自动隐身）"
                        : $"当前 {_snap.TotalWindowCount} 个窗口（已从录屏抹除 {_snap.ProtectedWindowCount} 个）";
                return $"{_snap.ExeName}   ·   {winPart}";
            }
        }

        public string StatusText => _snap.State switch
        {
            ProtectionState.Protected => _snap.TotalWindowCount > 0 ? $"🛡️ 已完全隐身 ({_snap.ProtectedWindowCount}窗)" : "🛡️ 后台隐身守护",
            ProtectionState.SavedOffline => "● 离线布防 (启动即隐)",
            ProtectionState.AccessDeniedRequiresAdmin => "⚠ 需点右上角提权",
            ProtectionState.PartialOrPending => _snap.Windows.Any(w => w.SingleWindowTargeted) && !IsStealthChecked
                ? $"🪟 单窗隐身 ({_snap.ProtectedWindowCount}/{_snap.TotalWindowCount})"
                : "正在同步...",
            _ => "录屏可见"
        };

        // Distinct Semantic Card Background, Border & Left Bar Brushes
        public Brush CardSurfaceBrush => _snap.State switch
        {
            ProtectionState.Protected => SurfaceProtected,
            ProtectionState.SavedOffline => SurfaceOffline,
            ProtectionState.AccessDeniedRequiresAdmin => SurfaceWarning,
            ProtectionState.PartialOrPending when _snap.ProtectedWindowCount > 0 => SurfaceProtected,
            _ => SurfaceVisible
        };

        public Brush CardBorderBrush => _snap.State switch
        {
            ProtectionState.Protected => BorderProtected,
            ProtectionState.SavedOffline => BorderOffline,
            ProtectionState.AccessDeniedRequiresAdmin => BorderWarning,
            ProtectionState.PartialOrPending when _snap.ProtectedWindowCount > 0 => BorderProtected,
            _ => BorderVisible
        };

        public Brush LeftAccentBarBrush => _snap.State switch
        {
            ProtectionState.Protected => BarProtected,
            ProtectionState.SavedOffline => BarOffline,
            ProtectionState.AccessDeniedRequiresAdmin => BarWarning,
            ProtectionState.PartialOrPending when _snap.ProtectedWindowCount > 0 => BarProtected,
            _ => BarVisible
        };

        public Brush StatusFgBrush => _snap.State switch
        {
            ProtectionState.Protected => PillEmeraldFg,
            ProtectionState.SavedOffline => PillIndigoFg,
            ProtectionState.AccessDeniedRequiresAdmin or ProtectionState.PartialOrPending => PillAmberFg,
            _ => PillSlateFg
        };

        public Brush StatusBgBrush => _snap.State switch
        {
            ProtectionState.Protected => PillEmeraldBg,
            ProtectionState.SavedOffline => PillIndigoBg,
            ProtectionState.AccessDeniedRequiresAdmin or ProtectionState.PartialOrPending => PillAmberBg,
            _ => PillSlateBg
        };

        public Brush StatusBorderBrush => _snap.State switch
        {
            ProtectionState.Protected => PillEmeraldBd,
            ProtectionState.SavedOffline => PillIndigoBd,
            ProtectionState.AccessDeniedRequiresAdmin or ProtectionState.PartialOrPending => PillAmberBd,
            _ => PillSlateBd
        };

        // Visual Self-Explanatory Active Layer Chips
        public Visibility LayerChipsVisibility => (_snap.State == ProtectionState.Protected || IsStealthChecked)
            ? Visibility.Visible
            : Visibility.Collapsed;

        public Visibility ChipTaskbarVisibility => HideTaskbar ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ChipSwitcherVisibility => HideSwitcher ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ChipTrayVisibility => HideTray ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ChipAudioMuteVisibility => MuteAudio ? Visibility.Visible : Visibility.Collapsed;

        public Visibility GhostBadgeVisibility => (_snap.Rule is { Enabled: true, GhostEnabled: true })
            ? Visibility.Visible
            : Visibility.Collapsed;

        public string GhostBadgeText => _snap.Rule is { GhostClickThrough: true }
            ? $"👻 提词穿透 {GhostOpacityPercent}"
            : $"👻 悬浮置顶 {GhostOpacityPercent}";

        public Visibility SummonButtonVisibility => (_snap.IsRunning && _snap.TotalWindowCount > 0 && (_snap.IsRuleActive || _snap.ProtectedWindowCount > 0))
            ? Visibility.Visible
            : Visibility.Collapsed;

        public string ExpandButtonLabel => _isExpanded ? "收起 ▴" : "精控 ▾";
        public Visibility DrawerVisibility => _isExpanded ? Visibility.Visible : Visibility.Collapsed;

        public bool HideTaskbar => _snap.Rule?.HideTaskbar ?? true;
        public bool HideSwitcher => _snap.Rule?.HideSwitcher ?? true;
        public bool HideTray => _snap.Rule?.HideTray ?? true;
        public bool IncludeCompanions => _snap.Rule?.IncludeFolderCompanions ?? true;
        public bool MuteAudio => _snap.Rule?.MuteAudio ?? false;

        public bool GhostEnabled => _snap.Rule?.GhostEnabled ?? false;
        public bool GhostClickThrough => _snap.Rule?.GhostClickThrough ?? false;
        public double GhostOpacity
        {
            get => _snap.Rule?.GhostOpacity ?? 215;
            set
            {
                if (_snap.Rule != null)
                {
                    _snap.Rule.GhostOpacity = (byte)Math.Clamp((int)Math.Round(value), 65, 255);
                    OnPropertyChanged();
                    OnPropertyChanged(nameof(GhostOpacityPercent));
                    OnPropertyChanged(nameof(GhostBadgeText));
                }
            }
        }

        public string GhostOpacityPercent => $"{(int)Math.Round((_snap.Rule?.GhostOpacity ?? 215) / 255.0 * 100)}%";

        public Visibility WindowsSectionVisibility => _snap.Windows.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        public WindowRowViewModel[] Windows => _snap.Windows.Select(w => new WindowRowViewModel(w, IsStealthChecked)).ToArray();

        public Visibility OfflineRemoveVisibility => (!_snap.IsRunning && _snap.Rule != null)
            ? Visibility.Visible
            : Visibility.Collapsed;

        private void NotifyAll() => OnPropertyChanged(string.Empty);

        private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
