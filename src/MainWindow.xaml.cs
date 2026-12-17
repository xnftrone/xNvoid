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

    // Restrained, high-taste industrial light surface tokens
    private static readonly SolidColorBrush CardNormalBg = FrozenBrush("#FFFFFF");
    private static readonly SolidColorBrush CardNormalBd = FrozenBrush("#DCE3EE");

    private static readonly SolidColorBrush CardActiveBg = FrozenBrush("#F7FEFA");
    private static readonly SolidColorBrush CardActiveBd = FrozenBrush("#7CE3B3");

    private static readonly SolidColorBrush CardWarningBd = FrozenBrush("#FCD34D");

    private static readonly SolidColorBrush DotEmerald = FrozenBrush("#10B981");
    private static readonly SolidColorBrush DotIndigo = FrozenBrush("#6366F1");
    private static readonly SolidColorBrush DotCyan = FrozenBrush("#0284C7");
    private static readonly SolidColorBrush DotAmber = FrozenBrush("#F59E0B");
    private static readonly SolidColorBrush DotSlate = FrozenBrush("#CBD5E1");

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
        SyncControlsFromSettings();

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
            SyncControlsFromSettings();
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
                    SyncControlsFromSettings();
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
    // Left Rail & Self-Camouflage Controls
    // ========================================================================
    private void SyncControlsFromSettings()
    {
        _syncingUi = true;
        try
        {
            var s = _controller.GetSettingsSnapshot();
            ChkMasterStealth.IsChecked = s.MasterStealthEnabled;
            MasterLed.Fill = s.MasterStealthEnabled ? DotEmerald : DotAmber;

            ChkSelfCapture.IsChecked = s.SelfCaptureExcluded;
            ChkSelfShell.IsChecked = s.SelfHideFromTaskbarAndSwitcher;
            ChkSelfTray.IsChecked = s.SelfHideTrayIcon;

            bool selfProtected = s.MasterStealthEnabled && s.SelfCaptureExcluded;
            SelfStatusDot.Fill = selfProtected ? DotCyan : DotAmber;
            StatSelfMode.Text = selfProtected
                ? (s.SelfHideFromTaskbarAndSwitcher ? "全隐" : "隐形")
                : "可见";
            StatSelfMode.Foreground = selfProtected ? DotCyan : DotAmber;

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
        SyncControlsFromSettings();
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
        SyncControlsFromSettings();
        TriggerRefreshApps();
    }

    private void OnHideToStealthClick(object sender, RoutedEventArgs e) => HideConsoleToBackground();

    private void OnMaximizeClick(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
        RootFrame.CornerRadius = new CornerRadius(WindowState == WindowState.Maximized ? 0 : 11);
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
            Title = "选择应用程序 (.exe)",
            Filter = "应用程序 (*.exe)|*.exe",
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
        SyncControlsFromSettings();

        var nonSelf = all.Where(a => !a.IsSelf).ToArray();
        int hiddenCount = nonSelf.Count(a => a.IsRuleActive || a.Windows.Any(w => w.SingleWindowTargeted));
        int ghostCount = nonSelf.Count(a => a.Rule is { Enabled: true, GhostEnabled: true });
        int totalProtectedWins = nonSelf.Sum(g => g.ProtectedWindowCount);

        CntAll.Text = nonSelf.Length.ToString();
        CntHidden.Text = hiddenCount.ToString();
        CntGhost.Text = ghostCount.ToString();

        StatAppsCount.Text = hiddenCount.ToString();
        StatWinsCount.Text = totalProtectedWins.ToString();

        bool anyAdminBlocked = nonSelf.Any(a => a.IsElevated) && !_controller.IsSelfElevated;
        BtnElevate.Visibility = anyAdminBlocked ? Visibility.Visible : Visibility.Collapsed;

        string query = BoxSearch.Text.Trim();
        bool onlyHidden = TabHidden.IsChecked == true;
        bool onlyGhost = TabGhost.IsChecked == true;

        var filtered = nonSelf.Where(g =>
        {
            if (onlyHidden && !(g.IsRuleActive || g.Windows.Any(w => w.SingleWindowTargeted)))
                return false;
            if (onlyGhost && g.Rule is not { Enabled: true, GhostEnabled: true })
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
    // Direct-Manipulation Card Capability Handlers
    // ========================================================================
    private void OnAppStealthToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        _controller.SetAppStealth(vm.ExePath, !vm.IsStealthChecked, vm.DisplayName);
        TriggerRefreshApps();
    }

    private void OnCapTaskbarClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        _controller.UpdateAppRule(vm.ExePath, r => r.HideTaskbar = !vm.HideTaskbar);
        TriggerRefreshApps();
    }

    private void OnCapSwitcherClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        _controller.UpdateAppRule(vm.ExePath, r => r.HideSwitcher = !vm.HideSwitcher);
        TriggerRefreshApps();
    }

    private void OnCapTrayClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        _controller.UpdateAppRule(vm.ExePath, r => r.HideTray = !vm.HideTray);
        TriggerRefreshApps();
    }

    private void OnCapMuteClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        _controller.UpdateAppRule(vm.ExePath, r => r.MuteAudio = !vm.MuteAudio);
        TriggerRefreshApps();
    }

    private void OnCapGhostClick(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        bool next = !vm.GhostEnabled;
        _controller.UpdateAppRule(vm.ExePath, r =>
        {
            r.Enabled = true;
            r.GhostEnabled = next;
            if (next) r.GhostClickThrough = true;
            else r.GhostClickThrough = false;
        });
        TriggerRefreshApps();
    }

    private void OnGhostClickThruToggle(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.Tag is not AppCardViewModel vm) return;
        _controller.UpdateAppRule(vm.ExePath, r => r.GhostClickThrough = !vm.GhostClickThrough);
        TriggerRefreshApps();
    }

    private void OnGhostOpacityChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (sender is not Slider sl || sl.Tag is not AppCardViewModel vm || vm.IsUpdating) return;
        byte val = (byte)Math.Clamp((int)Math.Round(e.NewValue), 65, 255);
        _controller.UpdateAppRule(vm.ExePath, r => r.GhostOpacity = val);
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
    // Right Studio Live Monitor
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
        CenterCaptionBtns.Visibility = _mirrorDrawerOpen ? Visibility.Collapsed : Visibility.Visible;
        ColMirror.Width = _mirrorDrawerOpen ? new GridLength(346) : new GridLength(0);
        TxtToggleMirror.Text = _mirrorDrawerOpen ? "收起实况" : "展开实况";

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
        MirrorRecDot.Fill = live ? DotEmerald : DotSlate;
        TxtMirrorOverlay.Text = live ? "DWM LIVE" : "PAUSED";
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

        var bmp = ScreenMirrorService.CapturePreview(mon.Bounds, maxPreviewWidth: 760);
        if (bmp != null)
        {
            ImgMirror.Source = bmp;
            TxtMirrorOverlay.Text = $"LIVE · {mon.Bounds.Width}×{mon.Bounds.Height}";
        }
    }

    // ========================================================================
    // Minimalist ViewModels
    // ========================================================================
    internal sealed class WindowRowViewModel
    {
        public nint Handle { get; }
        public string Title { get; }
        public Brush DotBrush { get; }
        public bool IsSingleTargeted { get; }
        public bool IsWindowStealthed { get; }
        public bool CanToggleSingleWindow { get; }
        public string PillLabel { get; }

        public WindowRowViewModel(WindowSnapshot w, bool wholeAppRuleActive)
        {
            Handle = w.Handle;
            Title = w.Title;
            IsSingleTargeted = w.SingleWindowTargeted;
            IsWindowStealthed = wholeAppRuleActive || w.SingleWindowTargeted || w.ExcludedFromCapture;
            CanToggleSingleWindow = !wholeAppRuleActive;
            DotBrush = w.ExcludedFromCapture ? DotEmerald : DotSlate;
            PillLabel = w.ExcludedFromCapture ? "已隐" : "可见";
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
            OnPropertyChanged(nameof(MultiWinButtonLabel));
        }

        public string ExePath => _snap.ExePath;
        public string DisplayName => _snap.DisplayName;
        public string Monogram => string.IsNullOrEmpty(_snap.DisplayName) ? "A" : _snap.DisplayName[..1].ToUpperInvariant();
        public ImageSource? Icon => _icon;
        public Visibility FallbackIconVisibility => _icon == null ? Visibility.Visible : Visibility.Collapsed;

        public Visibility AdminTagVisibility => _snap.IsElevated ? Visibility.Visible : Visibility.Collapsed;
        public Visibility OfflineBadgeVisibility => (!_snap.IsRunning && _snap.Rule != null) ? Visibility.Visible : Visibility.Collapsed;

        public bool IsStealthChecked => _snap.Rule?.Enabled == true;
        public bool CanTogglePrimary => !_snap.IsSelf;

        public string CompactMeta
        {
            get
            {
                string arch = _snap.IsRunning ? (_snap.Is32Bit ? " · x86" : " · x64") : "";
                string win = !_snap.IsRunning
                    ? " · 待启动"
                    : _snap.TotalWindowCount > 1
                        ? $" · {_snap.TotalWindowCount} 窗"
                        : "";
                return $"{_snap.ExeName}{arch}{win}";
            }
        }

        public Brush LedDotBrush => _snap.State switch
        {
            ProtectionState.Protected => DotEmerald,
            ProtectionState.SavedOffline => DotIndigo,
            ProtectionState.AccessDeniedRequiresAdmin => DotAmber,
            ProtectionState.PartialOrPending when _snap.ProtectedWindowCount > 0 => DotEmerald,
            _ => DotSlate
        };

        public Brush CardSurfaceBrush => IsStealthChecked || _snap.ProtectedWindowCount > 0 ? CardActiveBg : CardNormalBg;

        public Brush CardBorderBrush => _snap.State switch
        {
            ProtectionState.Protected => CardActiveBd,
            ProtectionState.AccessDeniedRequiresAdmin => CardWarningBd,
            ProtectionState.PartialOrPending when _snap.ProtectedWindowCount > 0 => CardActiveBd,
            _ => CardNormalBd
        };

        public Visibility InlinePillsVisibility => IsStealthChecked ? Visibility.Visible : Visibility.Collapsed;

        public Visibility SummonButtonVisibility => (_snap.IsRunning && _snap.TotalWindowCount > 0 && (_snap.IsRuleActive || _snap.ProtectedWindowCount > 0))
            ? Visibility.Visible
            : Visibility.Collapsed;

        public Visibility MultiWinButtonVisibility => (_snap.Windows.Length > 1 || _snap.Windows.Any(w => w.SingleWindowTargeted))
            ? Visibility.Visible
            : Visibility.Collapsed;

        public string MultiWinButtonLabel => _isExpanded
            ? $"{_snap.Windows.Length} 窗 ▴"
            : $"{_snap.Windows.Length} 窗 ▾";

        public Visibility DrawerVisibility => (_isExpanded && _snap.Windows.Length > 0)
            ? Visibility.Visible
            : Visibility.Collapsed;

        public bool HideTaskbar => _snap.Rule?.HideTaskbar ?? true;
        public bool HideSwitcher => _snap.Rule?.HideSwitcher ?? true;
        public bool HideTray => _snap.Rule?.HideTray ?? true;
        public bool MuteAudio => _snap.Rule?.MuteAudio ?? false;

        public bool GhostEnabled => _snap.Rule?.GhostEnabled ?? false;
        public bool GhostClickThrough => _snap.Rule?.GhostClickThrough ?? false;
        public Visibility GhostStripVisibility => (IsStealthChecked && GhostEnabled) ? Visibility.Visible : Visibility.Collapsed;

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
                }
            }
        }

        public string GhostOpacityPercent => $"{(int)Math.Round((_snap.Rule?.GhostOpacity ?? 215) / 255.0 * 100)}%";

        public WindowRowViewModel[] Windows => _snap.Windows.Select(w => new WindowRowViewModel(w, IsStealthChecked)).ToArray();

        public Visibility OfflineRemoveVisibility => (!_snap.IsRunning && _snap.Rule != null)
            ? Visibility.Visible
            : Visibility.Collapsed;

        private void NotifyAll() => OnPropertyChanged(string.Empty);

        private void OnPropertyChanged([CallerMemberName] string? prop = null) =>
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(prop));
    }
}
