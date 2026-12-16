using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace XNvoid.Core;

public sealed class StealthController : IDisposable
{
    private const uint MAGIC_CMD = 0x564E5843; // 'CXNV'
    private const uint PROTO_VER = 2;

    private const uint MODE_DISABLED = 0;
    private const uint MODE_ALL_WINDOWS = 1;
    private const uint MODE_SPECIFIC_HWNDS = 2;
    private const uint MODE_DETACH_UNLOAD = 3;

    private const uint FLAG_HIDE_CAPTURE = 1u << 0;
    private const uint FLAG_HIDE_TASKBAR = 1u << 1;
    private const uint FLAG_HIDE_SWITCHER = 1u << 2;
    private const uint FLAG_HIDE_TRAY = 1u << 3;
    private const uint FLAG_GHOST_ENABLED = 1u << 4;
    private const uint FLAG_GHOST_CLICKTHRU = 1u << 5;
    private const uint FLAG_GHOST_TOPMOST = 1u << 6;
    private const uint FLAG_BRING_TO_FRONT = 1u << 7;

    private static readonly HashSet<string> CriticalSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "Registry", "Memory Compression",
        "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe",
        "services.exe", "lsass.exe", "svchost.exe", "dwm.exe",
        "fontdrvhost.exe", "sihost.exe", "taskhostw.exe",
        "SearchHost.exe", "StartMenuExperienceHost.exe", "ShellExperienceHost.exe",
        "TextInputHost.exe", "Widgets.exe", "ShellHost.exe", "LockApp.exe",
        "SecurityHealthSystray.exe", "SecurityHealthService.exe", "audiodg.exe"
    };

    private readonly string _configPath;
    private readonly string _ipcDir;
    private readonly uint _selfPid;
    private readonly string _selfExePath;
    private readonly bool _selfIsElevated;
    private readonly uint _wmSyncCmd;

    private readonly TrayStealthService _trayService;
    private readonly AudioMuteService _audioService;
    private readonly CancellationTokenSource _cts = new();

    private readonly object _configLock = new();
    private GlobalSettings _settings = new();
    private readonly Dictionary<string, StealthRule> _rulesByPath = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<nint, bool> _singleWindowTargets = new();

    // Tracked PIDs that we have written cmd-<pid>.bin for or injected into
    private readonly ConcurrentDictionary<uint, byte[]> _lastSentPayloads = new();
    private readonly ConcurrentDictionary<uint, long> _lastInjectAttemptTick = new();
    private readonly ConcurrentDictionary<uint, ProcMeta> _procCache = new();
    private readonly ConcurrentDictionary<uint, bool> _accessDeniedPids = new();

    // Out-of-context WinEvent hooks (must remain rooted on instance!)
    private readonly NativeMethods.WinEventDelegate _winEventProc;
    private readonly NativeMethods.WinEventDelegate _selfWinEventProc;
    private nint _hookCreateShow;
    private nint _hookMinForeground;
    private nint _hookSelfWindows;
    private nint _ctrlBeaconHwnd;

    private NativeMethods.ITaskbarList? _selfTaskbarList;
    private readonly HashSet<nint> _selfWindows = [];
    private readonly Dictionary<nint, long> _selfOrigExStyles = [];

    private System.Threading.Timer? _maintenanceTimer;
    private int _reconcileRunning;
    private int _reconcileQueued;
    private bool _started;
    private bool _disposed;

    public event Action? StateChanged;

    public uint SelfPid => _selfPid;
    public string SelfExePath => _selfExePath;
    public bool IsSelfElevated => _selfIsElevated;

    private sealed record ProcMeta(string ExePath, string ExeName, bool Is32Bit, bool IsElevated, bool AccessDenied, long CachedAtTick);

    public StealthController()
    {
        RuntimeExtractor.Initialize();
        _selfPid = (uint)Environment.ProcessId;
        _selfExePath = NormalizePath(Environment.ProcessPath ?? Process.GetCurrentProcess().MainModule?.FileName ?? "");
        _selfIsElevated = CheckCurrentProcessElevated();
        _wmSyncCmd = NativeMethods.RegisterWindowMessage("xNvoid.Agent.Sync.v2");

        _configPath = Path.Combine(RuntimeExtractor.DataDirectory, "config-v2.json");
        _ipcDir = Path.Combine(RuntimeExtractor.DataDirectory, "ipc");
        Directory.CreateDirectory(_ipcDir);
        CleanupStaleIpcFiles();

        _trayService = new TrayStealthService(RuntimeExtractor.DataDirectory);
        _audioService = new AudioMuteService();
        _winEventProc = OnDesktopWinEvent;
        _selfWinEventProc = OnSelfProcessWinEvent;

        LoadSettings();
    }

    private void CleanupStaleIpcFiles()
    {
        try
        {
            foreach (string f in Directory.EnumerateFiles(_ipcDir, "cmd-*.bin"))
            {
                try { File.Delete(f); } catch { }
            }
        }
        catch { }
    }

    public GlobalSettings GetSettingsSnapshot()
    {
        lock (_configLock)
        {
            return JsonSerializer.Deserialize<GlobalSettings>(JsonSerializer.Serialize(_settings)) ?? new GlobalSettings();
        }
    }

    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        try
        {
            _selfTaskbarList = (NativeMethods.ITaskbarList)new NativeMethods.TaskbarListCom();
            _selfTaskbarList.HrInit();
        }
        catch { }

        // Create controller liveness beacon window under HWND_MESSAGE (cross-IL fallback liveness signal for agents)
        _ctrlBeaconHwnd = NativeMethods.CreateWindowEx(
            0, "STATIC", $"xNvoid.Ctrl.{_selfPid}", 0,
            0, 0, 0, 0, NativeMethods.HWND_MESSAGE, 0, 0, 0);

        // Install desktop-wide WinEventHooks on current UI thread message pump
        uint flags = NativeMethods.WINEVENT_OUTOFCONTEXT | NativeMethods.WINEVENT_SKIPOWNPROCESS;
        _hookCreateShow = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_CREATE, NativeMethods.EVENT_OBJECT_SHOW,
            0, _winEventProc, 0, 0, flags);
        _hookMinForeground = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_SYSTEM_FOREGROUND, NativeMethods.EVENT_SYSTEM_MINIMIZEEND,
            0, _winEventProc, 0, 0, flags);

        // Automatically protect ALL own top-level popups, tooltips, dropdowns & OpenFileDialogs from screen capture!
        _hookSelfWindows = NativeMethods.SetWinEventHook(
            NativeMethods.EVENT_OBJECT_CREATE, NativeMethods.EVENT_OBJECT_SHOW,
            0, _selfWinEventProc, _selfPid, 0, NativeMethods.WINEVENT_OUTOFCONTEXT);

        TriggerReconcile();
        _maintenanceTimer = new System.Threading.Timer(_ =>
        {
            if (!_cts.IsCancellationRequested)
                TriggerReconcile();
        }, null, 1000, 1000);
    }

    private void TriggerReconcile()
    {
        if (_disposed || _cts.IsCancellationRequested) return;
        if (Interlocked.CompareExchange(ref _reconcileRunning, 1, 0) != 0)
        {
            Interlocked.Exchange(ref _reconcileQueued, 1);
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                do
                {
                    Interlocked.Exchange(ref _reconcileQueued, 0);
                    await ReconcileEnvironmentCoreAsync().ConfigureAwait(false);
                }
                while (Interlocked.CompareExchange(ref _reconcileQueued, 0, 1) == 1 && !_disposed);
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _reconcileRunning, 0);
            }
        });
    }

    private static nint FindAgentMessageWindow(uint pid) =>
        NativeMethods.FindWindowEx(NativeMethods.HWND_MESSAGE, 0, null, $"xNvoid.Agent.{pid}");

    private static bool IsAgentConnected(uint pid) => FindAgentMessageWindow(pid) != 0;

    // ========================================================================
    // Self-Stealth Management for xNvoid GUI & Auxiliary Popups
    // ========================================================================
    public void RegisterSelfWindow(nint hwnd, bool isPrimaryMainWindow = false)
    {
        if (hwnd == 0) return;
        lock (_configLock)
        {
            _selfWindows.Add(hwnd);
            if (isPrimaryMainWindow && !_selfOrigExStyles.ContainsKey(hwnd))
            {
                _selfOrigExStyles[hwnd] = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            }
        }
        ApplySelfStealthSettings();
    }

    public void ApplySelfStealthSettings()
    {
        bool excludeCapture;
        bool hideSelfShell;
        nint[] windows;
        lock (_configLock)
        {
            excludeCapture = _settings.MasterStealthEnabled && _settings.SelfCaptureExcluded;
            hideSelfShell = _settings.MasterStealthEnabled && _settings.SelfHideFromTaskbarAndSwitcher;
            windows = _selfWindows.Where(NativeMethods.IsWindow).ToArray();
        }

        foreach (nint hwnd in windows)
        {
            NativeMethods.SetWindowDisplayAffinity(hwnd, excludeCapture ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);

            int dark = 1;
            NativeMethods.DwmSetWindowAttribute(hwnd, NativeMethods.DWMWA_USE_IMMERSIVE_DARK_MODE, ref dark, 4);

            bool isMain;
            long origEx;
            lock (_configLock)
            {
                isMain = _selfOrigExStyles.TryGetValue(hwnd, out origEx);
            }
            if (!isMain) continue;

            long curEx = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE);
            if (hideSelfShell)
            {
                long nextEx = (curEx & ~NativeMethods.WS_EX_APPWINDOW) | NativeMethods.WS_EX_TOOLWINDOW;
                if (curEx != nextEx) NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (nint)nextEx);
                _selfTaskbarList?.DeleteTab(hwnd);
            }
            else
            {
                long nextEx = (curEx & ~(NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_APPWINDOW))
                              | (origEx & (NativeMethods.WS_EX_TOOLWINDOW | NativeMethods.WS_EX_APPWINDOW));
                if (curEx != nextEx) NativeMethods.SetWindowLongPtr(hwnd, NativeMethods.GWL_EXSTYLE, (nint)nextEx);
                if (NativeMethods.IsWindowVisible(hwnd))
                    _selfTaskbarList?.AddTab(hwnd);
            }
        }
    }

    private void OnSelfProcessWinEvent(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || idObject != 0 || idChild != 0 || hwnd == 0 || !NativeMethods.IsWindow(hwnd))
            return;
        long style = NativeMethods.GetWindowLongPtr(hwnd, NativeMethods.GWL_STYLE);
        if ((style & NativeMethods.WS_CHILD) != 0) return;

        bool exclude;
        lock (_configLock)
        {
            _selfWindows.Add(hwnd);
            exclude = _settings.MasterStealthEnabled && _settings.SelfCaptureExcluded;
        }
        NativeMethods.SetWindowDisplayAffinity(hwnd, exclude ? NativeMethods.WDA_EXCLUDEFROMCAPTURE : NativeMethods.WDA_NONE);
    }

    // ========================================================================
    // Public Rule & Control Mutations
    // ========================================================================
    public void SetMasterStealth(bool enabled)
    {
        lock (_configLock)
        {
            _settings.MasterStealthEnabled = enabled;
            SaveSettingsLocked();
        }
        ApplySelfStealthSettings();
        TriggerReconcile();
        RaiseStateChanged();
    }

    public void UpdateGlobalOptions(Action<GlobalSettings> mutator)
    {
        lock (_configLock)
        {
            mutator(_settings);
            SaveSettingsLocked();
        }
        ApplySelfStealthSettings();
        TriggerReconcile();
        RaiseStateChanged();
    }

    public StealthRule SetAppStealth(string exePath, bool enabled, string? displayName = null)
    {
        string norm = NormalizePath(exePath);
        StealthRule rule;
        lock (_configLock)
        {
            if (!_rulesByPath.TryGetValue(norm, out rule!))
            {
                rule = new StealthRule
                {
                    ExePath = norm,
                    DisplayName = displayName ?? GetFriendlyProductName(norm),
                    Enabled = enabled
                };
                _rulesByPath[norm] = rule;
                _settings.Rules.Add(rule);
            }
            else
            {
                rule.Enabled = enabled;
                if (!string.IsNullOrWhiteSpace(displayName))
                    rule.DisplayName = displayName!;
            }
            SaveSettingsLocked();
        }

        TriggerReconcile();
        RaiseStateChanged();
        return rule;
    }

    public void UpdateAppRule(string exePath, Action<StealthRule> mutator)
    {
        string norm = NormalizePath(exePath);
        lock (_configLock)
        {
            if (!_rulesByPath.TryGetValue(norm, out var rule))
            {
                rule = new StealthRule
                {
                    ExePath = norm,
                    DisplayName = GetFriendlyProductName(norm),
                    Enabled = true
                };
                _rulesByPath[norm] = rule;
                _settings.Rules.Add(rule);
            }
            mutator(rule);
            SaveSettingsLocked();
        }

        TriggerReconcile();
        RaiseStateChanged();
    }

    public void RemoveOfflineRule(string exePath)
    {
        string norm = NormalizePath(exePath);
        lock (_configLock)
        {
            if (_rulesByPath.Remove(norm))
            {
                _settings.Rules.RemoveAll(r => string.Equals(NormalizePath(r.ExePath), norm, StringComparison.OrdinalIgnoreCase));
                SaveSettingsLocked();
            }
        }
        TriggerReconcile();
        RaiseStateChanged();
    }

    public void SetSingleWindowStealth(nint hwnd, bool hidden)
    {
        if (hwnd == 0) return;
        if (hidden) _singleWindowTargets[hwnd] = true;
        else _singleWindowTargets.TryRemove(hwnd, out _);

        TriggerReconcile();
        RaiseStateChanged();
    }

    public bool ToggleForegroundAppStealth()
    {
        nint fg = NativeMethods.GetForegroundWindow();
        if (fg == 0) return false;
        NativeMethods.GetWindowThreadProcessId(fg, out uint hostPid);
        if (hostPid == 0 || hostPid == _selfPid) return false;

        uint realPid = ResolveRealWindowPid(fg, hostPid);
        var meta = GetProcessMeta(realPid);
        if (string.IsNullOrEmpty(meta.ExePath) || CriticalSystemProcesses.Contains(meta.ExeName))
            return false;

        if (string.Equals(meta.ExeName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
        {
            string cls = GetWindowClass(fg);
            if (cls is "CabinetWClass" or "ExploreWClass")
            {
                bool nowHidden = !_singleWindowTargets.ContainsKey(fg);
                SetSingleWindowStealth(fg, nowHidden);
                return nowHidden;
            }
            return false;
        }

        bool currentlyEnabled;
        lock (_configLock)
        {
            currentlyEnabled = _rulesByPath.TryGetValue(meta.ExePath, out var r) && r.Enabled;
        }
        SetAppStealth(meta.ExePath, !currentlyEnabled);
        return !currentlyEnabled;
    }

    public void ToggleAllGhostClickThrough()
    {
        lock (_configLock)
        {
            var activeRules = _settings.Rules.Where(r => r.Enabled).ToList();
            if (activeRules.Count == 0) return;

            bool anyNotClickThru = activeRules.Any(r => !r.GhostEnabled || !r.GhostClickThrough);
            foreach (var r in activeRules)
            {
                if (anyNotClickThru)
                {
                    r.GhostEnabled = true;
                    r.GhostClickThrough = true;
                    r.GhostTopmost = true;
                }
                else
                {
                    r.GhostClickThrough = false;
                }
            }
            SaveSettingsLocked();
        }
        TriggerReconcile();
        RaiseStateChanged();
    }

    public Task SummonAppWindowsAsync(string exePath)
    {
        string norm = NormalizePath(exePath);
        var snaps = ScanDesktopApps();
        var group = snaps.FirstOrDefault(g => string.Equals(g.ExePath, norm, StringComparison.OrdinalIgnoreCase));
        if (group == null) return Task.CompletedTask;

        foreach (var w in group.Windows)
        {
            if (NativeMethods.IsIconic(w.Handle))
                NativeMethods.ShowWindow(w.Handle, NativeMethods.SW_RESTORE);
            NativeMethods.SetForegroundWindow(w.Handle);
        }

        foreach (uint hostPid in group.Windows.Select(w => w.HostPid).Distinct())
        {
            WriteAndSignalAgentConfig(hostPid, forceResend: true, summonOneShot: true);
        }
        return Task.CompletedTask;
    }

    public void HandleExplorerRestarted()
    {
        ApplySelfStealthSettings();
        foreach (uint pid in _lastSentPayloads.Keys.ToArray())
        {
            WriteAndSignalAgentConfig(pid, forceResend: true);
        }
        TriggerReconcile();
    }

    // ========================================================================
    // Desktop Window & Process Discovery Snapshot for GUI
    // ========================================================================
    public AppGroupSnapshot[] ScanDesktopApps()
    {
        foreach (nint h in _singleWindowTargets.Keys.ToArray())
        {
            if (!NativeMethods.IsWindow(h)) _singleWindowTargets.TryRemove(h, out _);
        }

        var windows = new List<(nint Handle, uint HostPid, uint RealPid, string ExePath, string ExeName, string Title, string ClassName, ProcMeta Meta)>();
        var sb = new StringBuilder(1024);

        NativeMethods.EnumWindows((h, _) =>
        {
            if (!NativeMethods.IsWindowVisible(h)) return true;

            NativeMethods.GetWindowThreadProcessId(h, out uint hostPid);
            if (hostPid == 0) return true;

            sb.Clear();
            if (NativeMethods.GetClassName(h, sb, sb.Capacity) <= 0) return true;
            string cls = sb.ToString();

            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "NotifyIconOverflowWindow" or "TopLevelWindowForOverflowXamlIsland"
                or "Windows.UI.Core.CoreWindow" or "IME" or "MSCTFIME UI" or "SysShadow" or "#32768" or "tooltips_class32")
                return true;

            if (NativeMethods.DwmGetWindowAttribute(h, NativeMethods.DWMWA_CLOAKED, out uint cloaked, 4) == 0 && cloaked != 0)
                return true;

            if (!NativeMethods.IsIconic(h) &&
                NativeMethods.GetWindowRect(h, out var rc) &&
                (rc.Width <= 2 || rc.Height <= 2))
                return true;

            if (!_singleWindowTargets.ContainsKey(h))
            {
                if (NativeMethods.GetWindow(h, NativeMethods.GW_OWNER) != 0) return true;
                if (NativeMethods.GetWindowTextLength(h) == 0) return true;
            }

            uint realPid = ResolveRealWindowPid(h, hostPid, cls);
            ProcMeta meta = GetProcessMeta(realPid);
            if (string.IsNullOrEmpty(meta.ExePath)) return true;

            if (CriticalSystemProcesses.Contains(meta.ExeName)) return true;
            if (string.Equals(meta.ExeName, "explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                cls is not ("CabinetWClass" or "ExploreWClass"))
                return true;

            sb.Clear();
            NativeMethods.GetWindowText(h, sb, sb.Capacity);
            string title = sb.ToString();
            if (string.IsNullOrWhiteSpace(title)) title = meta.ExeName;

            windows.Add((h, hostPid, realPid, meta.ExePath, meta.ExeName, title, cls, meta));
            return true;
        }, 0);

        Dictionary<string, StealthRule> rulesSnap;
        bool masterOn;
        lock (_configLock)
        {
            masterOn = _settings.MasterStealthEnabled;
            rulesSnap = _rulesByPath.ToDictionary(k => k.Key, v => v.Value, StringComparer.OrdinalIgnoreCase);
        }

        var runningPidsByPath = GetRunningProcessesByPath();

        var allPaths = windows.Select(w => w.ExePath)
            .Union(rulesSnap.Keys, StringComparer.OrdinalIgnoreCase)
            .Distinct(StringComparer.OrdinalIgnoreCase);

        var groups = new List<AppGroupSnapshot>();
        foreach (string path in allPaths)
        {
            bool isSelf = string.Equals(path, _selfExePath, StringComparison.OrdinalIgnoreCase);
            rulesSnap.TryGetValue(path, out StealthRule? rule);
            if (rule == null && !isSelf)
            {
                rule = FindMatchingCompanionRule(path, rulesSnap.Values);
            }

            var winItems = windows.Where(w => string.Equals(w.ExePath, path, StringComparison.OrdinalIgnoreCase))
                .Select(w =>
                {
                    NativeMethods.GetWindowDisplayAffinity(w.Handle, out uint aff);
                    bool excluded = aff == NativeMethods.WDA_EXCLUDEFROMCAPTURE || aff == NativeMethods.WDA_MONITOR;
                    bool hiddenAltTab = !NativeMethods.IsAltTabEligible(w.Handle);
                    return new WindowSnapshot(
                        w.Handle,
                        w.HostPid,
                        w.RealPid,
                        w.Title,
                        w.ClassName,
                        NativeMethods.IsIconic(w.Handle),
                        aff,
                        excluded,
                        hiddenAltTab,
                        _singleWindowTargets.ContainsKey(w.Handle));
                })
                .OrderBy(w => w.Handle)
                .ToArray();

            runningPidsByPath.TryGetValue(path, out var pidsForExe);
            bool isRunning = isSelf || winItems.Length > 0 || (pidsForExe != null && pidsForExe.Count > 0);

            ProcMeta? sampleMeta = null;
            if (winItems.Length > 0)
                sampleMeta = GetProcessMeta(winItems[0].HostPid);
            else if (pidsForExe is { Count: > 0 })
                sampleMeta = GetProcessMeta(pidsForExe[0]);

            bool is32 = sampleMeta?.Is32Bit ?? false;
            bool isElev = sampleMeta?.IsElevated ?? false;
            bool denied = (!isSelf && isElev && !_selfIsElevated) ||
                          (pidsForExe != null && pidsForExe.Any(p => _accessDeniedPids.ContainsKey(p)));
            bool agentConnected = isSelf ||
                                  winItems.Any(w => IsAgentConnected(w.HostPid)) ||
                                  (pidsForExe != null && pidsForExe.Any(IsAgentConnected));

            int protCount = winItems.Count(w => w.ExcludedFromCapture);
            bool wantsProtection = masterOn && ((rule?.Enabled == true) || winItems.Any(w => w.SingleWindowTargeted));
            if (isSelf) wantsProtection = masterOn && _settings.SelfCaptureExcluded;

            ProtectionState state;
            if (!isRunning)
            {
                state = rule?.Enabled == true ? ProtectionState.SavedOffline : ProtectionState.Unprotected;
            }
            else if (denied && wantsProtection)
            {
                state = ProtectionState.AccessDeniedRequiresAdmin;
            }
            else if (wantsProtection)
            {
                if (winItems.Length == 0)
                    state = agentConnected ? ProtectionState.Protected : ProtectionState.PartialOrPending;
                else if (protCount == winItems.Length)
                    state = ProtectionState.Protected;
                else
                    state = ProtectionState.PartialOrPending;
            }
            else
            {
                state = protCount > 0 ? ProtectionState.PartialOrPending : ProtectionState.Unprotected;
            }

            string exeName = Path.GetFileName(path);
            string display = isSelf ? "xNvoid 隐身控制台 (自身)" : (rule?.DisplayName is { Length: > 0 } dn ? dn : GetFriendlyProductName(path));

            groups.Add(new AppGroupSnapshot(
                path, exeName, display, isSelf, isRunning, is32, isElev, denied, agentConnected,
                rule, state, winItems, protCount, winItems.Length));
        }

        return groups
            .OrderByDescending(g => g.IsSelf)
            .ThenByDescending(g => g.IsRuleActive || g.Windows.Any(w => w.SingleWindowTargeted))
            .ThenByDescending(g => g.IsRunning)
            .ThenBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    // ========================================================================
    // Event-Driven WinEventHook & Reconciliation Engine
    // ========================================================================
    private void OnDesktopWinEvent(
        nint hWinEventHook, uint eventType, nint hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (_disposed || idObject != 0 || idChild != 0 || hwnd == 0)
            return;

        NativeMethods.GetWindowThreadProcessId(hwnd, out uint hostPid);
        if (hostPid == 0 || hostPid == _selfPid) return;

        uint realPid = ResolveRealWindowPid(hwnd, hostPid);
        ProcMeta meta = GetProcessMeta(realPid);
        if (string.IsNullOrEmpty(meta.ExePath) || CriticalSystemProcesses.Contains(meta.ExeName))
            return;

        bool needsAttention = false;
        lock (_configLock)
        {
            if (!_settings.MasterStealthEnabled) return;
            if (_rulesByPath.TryGetValue(meta.ExePath, out var r) && r.Enabled)
                needsAttention = true;
            else if (FindMatchingCompanionRule(meta.ExePath, _settings.Rules) is { Enabled: true })
                needsAttention = true;
        }
        if (_singleWindowTargets.ContainsKey(hwnd))
            needsAttention = true;

        if (!needsAttention) return;

        _ = Task.Run(async () =>
        {
            WriteAndSignalAgentConfig(hostPid, forceResend: false);
            if (!IsAgentConnected(hostPid))
            {
                ProcMeta hostMeta = hostPid == realPid ? meta : GetProcessMeta(hostPid);
                await EnsureAgentInjectedAsync(hostPid, hostMeta).ConfigureAwait(false);
            }
        });
    }

    private async Task ReconcileEnvironmentCoreAsync()
    {
        if (_disposed || _cts.IsCancellationRequested) return;

        bool masterOn;
        List<StealthRule> activeRules;
        bool hideSelfTray;
        lock (_configLock)
        {
            masterOn = _settings.MasterStealthEnabled;
            activeRules = _settings.Rules.Where(r => r.Enabled).ToList();
            hideSelfTray = _settings.SelfHideTrayIcon;
        }

        // 1. Reconcile Windows 11 System Tray NotifyIconSettings registry promotion
        var hiddenTrayPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var hiddenTrayFolders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (masterOn)
        {
            if (hideSelfTray) hiddenTrayPaths.Add(_selfExePath);
            foreach (var r in activeRules.Where(r => r.HideTray))
            {
                hiddenTrayPaths.Add(NormalizePath(r.ExePath));
                if (r.IncludeFolderCompanions && TryGetSafeCompanionFolder(r.ExePath, out string folder))
                    hiddenTrayFolders.Add(folder);
            }
        }
        _trayService.Reconcile(hiddenTrayPaths, hiddenTrayFolders);

        // 2. Discover running processes & windows needing agents or config updates
        var runningByPath = GetRunningProcessesByPath();
        var mutePids = new HashSet<uint>();
        var neededHostPids = new HashSet<uint>();

        if (masterOn)
        {
            foreach (var (exePath, pids) in runningByPath)
            {
                if (string.Equals(exePath, _selfExePath, StringComparison.OrdinalIgnoreCase)) continue;
                string exeName = Path.GetFileName(exePath);
                if (CriticalSystemProcesses.Contains(exeName)) continue;

                StealthRule? rule = FindRuleForExe(exePath, activeRules);
                if (rule != null && rule.Enabled)
                {
                    if (rule.MuteAudio)
                    {
                        foreach (uint p in pids) mutePids.Add(p);
                    }

                    if (!string.Equals(exeName, "explorer.exe", StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(exeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        foreach (uint p in pids) neededHostPids.Add(p);
                    }
                }
            }

            foreach (var (hostPid, _) in CollectTargetedHostWindows(activeRules))
            {
                if (hostPid != _selfPid) neededHostPids.Add(hostPid);
            }
        }

        // 3. Reconcile CoreAudio WASAPI per-PID session mute
        _audioService.Reconcile(mutePids);

        // 4. Pre-stage config & inject missing agents
        bool changed = false;
        foreach (uint hostPid in neededHostPids)
        {
            WriteAndSignalAgentConfig(hostPid, forceResend: false);
            if (!IsAgentConnected(hostPid))
            {
                ProcMeta meta = GetProcessMeta(hostPid);
                if (!string.IsNullOrEmpty(meta.ExePath) && !CriticalSystemProcesses.Contains(meta.ExeName))
                {
                    if (await EnsureAgentInjectedAsync(hostPid, meta).ConfigureAwait(false))
                        changed = true;
                }
            }
        }

        // 5. Update any previously tracked agents (including those whose rules were just turned OFF!)
        foreach (uint trackedPid in _lastSentPayloads.Keys.ToArray())
        {
            if (neededHostPids.Contains(trackedPid)) continue;

            if (!IsAgentConnected(trackedPid))
            {
                _lastSentPayloads.TryRemove(trackedPid, out _);
                DeleteCmdFile(trackedPid);
            }
            else
            {
                // Rule was turned off -> push MODE_DISABLED so agent restores windows immediately
                WriteAndSignalAgentConfig(trackedPid, forceResend: false);
                changed = true;
            }
        }

        if (changed) RaiseStateChanged();
    }

    private Dictionary<uint, List<nint>> CollectTargetedHostWindows(List<StealthRule> activeRules)
    {
        var map = new Dictionary<uint, List<nint>>();
        var sb = new StringBuilder(256);

        NativeMethods.EnumWindows((h, _) =>
        {
            if (!NativeMethods.IsWindowVisible(h)) return true;
            NativeMethods.GetWindowThreadProcessId(h, out uint hostPid);
            if (hostPid == 0 || hostPid == _selfPid) return true;

            if (_singleWindowTargets.ContainsKey(h))
            {
                if (!map.TryGetValue(hostPid, out var list)) map[hostPid] = list = [];
                list.Add(h);
                return true;
            }

            sb.Clear();
            if (NativeMethods.GetClassName(h, sb, sb.Capacity) <= 0) return true;
            string cls = sb.ToString();

            if (cls is "CabinetWClass" or "ExploreWClass")
            {
                ProcMeta hm = GetProcessMeta(hostPid);
                if (string.Equals(hm.ExeName, "explorer.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var rule = FindRuleForExe(hm.ExePath, activeRules);
                    if (rule?.Enabled == true)
                    {
                        if (!map.TryGetValue(hostPid, out var list)) map[hostPid] = list = [];
                        list.Add(h);
                    }
                }
            }
            else if (cls == "ApplicationFrameWindow")
            {
                uint realPid = ResolveRealWindowPid(h, hostPid, cls);
                if (realPid != hostPid)
                {
                    ProcMeta rm = GetProcessMeta(realPid);
                    var rule = FindRuleForExe(rm.ExePath, activeRules);
                    if (rule?.Enabled == true)
                    {
                        if (!map.TryGetValue(hostPid, out var list)) map[hostPid] = list = [];
                        list.Add(h);
                    }
                }
            }
            return true;
        }, 0);

        return map;
    }

    // ========================================================================
    // Atomic Shared Config File + HWND_MESSAGE Signaling + Dual-Arch Injection
    // ========================================================================
    private string GetCmdFilePath(uint pid) => Path.Combine(_ipcDir, $"cmd-{pid}.bin");

    private void DeleteCmdFile(uint pid)
    {
        try
        {
            string p = GetCmdFilePath(pid);
            if (File.Exists(p)) File.Delete(p);
        }
        catch { }
    }

    private void WriteAndSignalAgentConfig(uint pid, bool forceResend, bool summonOneShot = false)
    {
        bool masterOn;
        List<StealthRule> activeRules;
        lock (_configLock)
        {
            masterOn = _settings.MasterStealthEnabled;
            activeRules = _settings.Rules.Where(r => r.Enabled).ToList();
        }

        ProcMeta hostMeta = GetProcessMeta(pid);
        bool isSharedHost = string.Equals(hostMeta.ExeName, "explorer.exe", StringComparison.OrdinalIgnoreCase) ||
                            string.Equals(hostMeta.ExeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

        uint mode = MODE_DISABLED;
        uint flags = 0;
        byte opacity = 220;
        List<ulong> targetHwnds = [];

        if (masterOn)
        {
            StealthRule? fullRule = !isSharedHost ? FindRuleForExe(hostMeta.ExePath, activeRules) : null;
            if (fullRule != null && fullRule.Enabled)
            {
                mode = MODE_ALL_WINDOWS;
                flags = BuildRuleFlags(fullRule, summonOneShot);
                opacity = fullRule.GhostOpacity;
            }
            else
            {
                var targetedByHost = CollectTargetedHostWindows(activeRules);
                if (targetedByHost.TryGetValue(pid, out var hwnds) && hwnds.Count > 0)
                {
                    mode = MODE_SPECIFIC_HWNDS;
                    targetHwnds.AddRange(hwnds.Select(h => (ulong)h));

                    StealthRule? hostOrChildRule = FindRuleForExe(hostMeta.ExePath, activeRules);
                    if (hostOrChildRule == null && string.Equals(hostMeta.ExeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        uint realPid = ResolveRealWindowPid(hwnds[0], pid, "ApplicationFrameWindow");
                        hostOrChildRule = FindRuleForExe(GetProcessMeta(realPid).ExePath, activeRules);
                    }

                    if (hostOrChildRule != null)
                    {
                        flags = BuildRuleFlags(hostOrChildRule, summonOneShot) & ~FLAG_HIDE_TRAY;
                        opacity = hostOrChildRule.GhostOpacity;
                    }
                    else
                    {
                        flags = FLAG_HIDE_CAPTURE | FLAG_HIDE_TASKBAR | FLAG_HIDE_SWITCHER | (summonOneShot ? FLAG_BRING_TO_FRONT : 0u);
                    }
                }
            }
        }

        byte[] payload = BuildCmdFileBytes(mode, flags, opacity, targetHwnds);
        bool unchanged = !forceResend && !summonOneShot &&
                         _lastSentPayloads.TryGetValue(pid, out var prev) &&
                         payload.AsSpan().SequenceEqual(prev);

        if (!unchanged)
        {
            WriteCmdFileAtomic(pid, payload);
            if (!summonOneShot)
                _lastSentPayloads[pid] = payload;
        }

        nint msgHwnd = FindAgentMessageWindow(pid);
        if (msgHwnd != 0 && (!unchanged || summonOneShot))
        {
            NativeMethods.PostMessage(msgHwnd, _wmSyncCmd, 0, summonOneShot ? 1 : 0);
        }
    }

    private void WriteCmdFileAtomic(uint pid, byte[] payload)
    {
        try
        {
            Directory.CreateDirectory(_ipcDir);
            string dest = GetCmdFilePath(pid);
            string tmp = dest + "." + Guid.NewGuid().ToString("N")[..6] + ".tmp";
            File.WriteAllBytes(tmp, payload);
            File.Move(tmp, dest, true);
        }
        catch { }
    }

    private static uint BuildRuleFlags(StealthRule r, bool summon)
    {
        uint f = FLAG_HIDE_CAPTURE;
        if (r.HideTaskbar) f |= FLAG_HIDE_TASKBAR;
        if (r.HideSwitcher) f |= FLAG_HIDE_SWITCHER;
        if (r.HideTray) f |= FLAG_HIDE_TRAY;
        if (r.GhostEnabled)
        {
            f |= FLAG_GHOST_ENABLED;
            if (r.GhostClickThrough) f |= FLAG_GHOST_CLICKTHRU;
            if (r.GhostTopmost) f |= FLAG_GHOST_TOPMOST;
        }
        if (summon) f |= FLAG_BRING_TO_FRONT;
        return f;
    }

    private byte[] BuildCmdFileBytes(uint mode, uint flags, byte opacity, List<ulong> hwnds)
    {
        int totalBytes = 28 + hwnds.Count * 8;
        byte[] buf = new byte[totalBytes];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), MAGIC_CMD);
        BitConverter.TryWriteBytes(buf.AsSpan(4, 4), PROTO_VER);
        BitConverter.TryWriteBytes(buf.AsSpan(8, 4), _selfPid);
        BitConverter.TryWriteBytes(buf.AsSpan(12, 4), mode);
        BitConverter.TryWriteBytes(buf.AsSpan(16, 4), flags);
        buf[20] = opacity;
        BitConverter.TryWriteBytes(buf.AsSpan(24, 4), (uint)hwnds.Count);
        for (int i = 0; i < hwnds.Count; i++)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(28 + i * 8, 8), hwnds[i]);
        }
        return buf;
    }

    private async Task<bool> EnsureAgentInjectedAsync(uint pid, ProcMeta meta)
    {
        if (pid == 0 || pid == _selfPid || IsAgentConnected(pid))
            return false;

        if (meta.IsElevated && !_selfIsElevated)
        {
            _accessDeniedPids[pid] = true;
            RaiseStateChanged();
            return false;
        }

        long now = Environment.TickCount64;
        if (_lastInjectAttemptTick.TryGetValue(pid, out long last) && (now - last) < 1500)
            return false;
        _lastInjectAttemptTick[pid] = now;

        bool ok = meta.Is32Bit
            ? await Inject32BitViaHelperAsync(pid).ConfigureAwait(false)
            : Inject64BitDirect(pid);

        if (!ok)
        {
            nint hTest = NativeMethods.OpenProcess(NativeMethods.PROCESS_INJECT_ACCESS, false, pid);
            if (hTest == 0 && Marshal.GetLastWin32Error() == 5)
            {
                _accessDeniedPids[pid] = true;
                RaiseStateChanged();
            }
            else if (hTest != 0)
            {
                NativeMethods.CloseHandle(hTest);
            }
            return false;
        }

        // Wait up to 400ms for agent HWND_MESSAGE readiness beacon
        for (int i = 0; i < 16; i++)
        {
            if (IsAgentConnected(pid))
            {
                _accessDeniedPids.TryRemove(pid, out _);
                return true;
            }
            await Task.Delay(25).ConfigureAwait(false);
        }
        return IsAgentConnected(pid);
    }

    private static bool Inject64BitDirect(uint pid)
    {
        nint hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_INJECT_ACCESS, false, pid);
        if (hProc == 0) return false;

        nint remoteMem = 0;
        nint hThread = 0;
        try
        {
            byte[] pathBytes = Encoding.Unicode.GetBytes(RuntimeExtractor.AgentX64Path + "\0");
            remoteMem = NativeMethods.VirtualAllocEx(
                hProc, 0, (nuint)pathBytes.Length,
                NativeMethods.MEM_COMMIT | NativeMethods.MEM_RESERVE,
                NativeMethods.PAGE_READWRITE);
            if (remoteMem == 0) return false;

            if (!NativeMethods.WriteProcessMemory(hProc, remoteMem, pathBytes, (nuint)pathBytes.Length, out nuint written) ||
                written != (nuint)pathBytes.Length)
                return false;

            nint hKernel32 = NativeMethods.GetModuleHandle("kernel32.dll");
            nint fnLoadLib = NativeMethods.GetProcAddress(hKernel32, "LoadLibraryW");
            if (fnLoadLib == 0) return false;

            hThread = NativeMethods.CreateRemoteThread(hProc, 0, 0, fnLoadLib, remoteMem, 0, out _);
            if (hThread == 0) return false;

            NativeMethods.WaitForSingleObject(hThread, 3500);
            NativeMethods.GetExitCodeThread(hThread, out uint exitCode);
            return exitCode != 0;
        }
        finally
        {
            if (hThread != 0) NativeMethods.CloseHandle(hThread);
            if (remoteMem != 0) NativeMethods.VirtualFreeEx(hProc, remoteMem, 0, NativeMethods.MEM_RELEASE);
            NativeMethods.CloseHandle(hProc);
        }
    }

    private static async Task<bool> Inject32BitViaHelperAsync(uint pid)
    {
        try
        {
            var psi = new ProcessStartInfo(RuntimeExtractor.HelperX86Path)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add(pid.ToString());
            psi.ArgumentList.Add(RuntimeExtractor.AgentX86Path);

            using Process? p = Process.Start(psi);
            if (p == null) return false;
            await p.WaitForExitAsync().ConfigureAwait(false);
            return p.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    // ========================================================================
    // Process & Window Metadata Helpers
    // ========================================================================
    private uint ResolveRealWindowPid(nint hwnd, uint hostPid, string? knownClassName = null)
    {
        string cls = knownClassName ?? GetWindowClass(hwnd);
        if (cls != "ApplicationFrameWindow") return hostPid;

        uint childPid = hostPid;
        var sb = new StringBuilder(128);
        NativeMethods.EnumChildWindows(hwnd, (child, _) =>
        {
            sb.Clear();
            if (NativeMethods.GetClassName(child, sb, sb.Capacity) > 0 &&
                sb.ToString() == "Windows.UI.Core.CoreWindow")
            {
                NativeMethods.GetWindowThreadProcessId(child, out uint cpid);
                if (cpid != 0 && cpid != hostPid)
                {
                    childPid = cpid;
                    return false;
                }
            }
            return true;
        }, 0);
        return childPid;
    }

    private static string GetWindowClass(nint hwnd)
    {
        var sb = new StringBuilder(128);
        return NativeMethods.GetClassName(hwnd, sb, sb.Capacity) > 0 ? sb.ToString() : "";
    }

    private ProcMeta GetProcessMeta(uint pid)
    {
        long now = Environment.TickCount64;
        if (_procCache.TryGetValue(pid, out var cached) && (now - cached.CachedAtTick) < 5000)
            return cached;

        nint hProc = NativeMethods.OpenProcess(NativeMethods.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0)
            return new ProcMeta("", "", false, false, true, now);

        try
        {
            var sb = new StringBuilder(1024);
            int cap = sb.Capacity;
            if (!NativeMethods.QueryFullProcessImageName(hProc, 0, sb, ref cap))
                return new ProcMeta("", "", false, false, false, now);

            string exePath = NormalizePath(sb.ToString());
            string exeName = Path.GetFileName(exePath);
            bool is32 = NativeMethods.IsWow64Process(hProc, out bool wow64) && wow64;
            bool isElev = IsProcessHandleElevated(hProc);

            var meta = new ProcMeta(exePath, exeName, is32, isElev, false, now);
            _procCache[pid] = meta;
            return meta;
        }
        finally
        {
            NativeMethods.CloseHandle(hProc);
        }
    }

    private Dictionary<string, List<uint>> GetRunningProcessesByPath()
    {
        var map = new Dictionary<string, List<uint>>(StringComparer.OrdinalIgnoreCase);
        var seenPids = new HashSet<uint>();

        void AddPid(uint pid)
        {
            if (pid <= 4 || !seenPids.Add(pid)) return;
            ProcMeta meta = GetProcessMeta(pid);
            if (string.IsNullOrEmpty(meta.ExePath)) return;
            if (!map.TryGetValue(meta.ExePath, out var list))
                map[meta.ExePath] = list = [];
            list.Add(pid);
        }

        NativeMethods.EnumWindows((h, _) =>
        {
            NativeMethods.GetWindowThreadProcessId(h, out uint pid);
            if (pid > 4) AddPid(pid);
            return true;
        }, 0);

        nint snap = NativeMethods.CreateToolhelp32Snapshot(0x00000002, 0);
        if (snap != 0 && snap != -1)
        {
            try
            {
                var pe = new NativeMethods.PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<NativeMethods.PROCESSENTRY32W>() };
                if (NativeMethods.Process32FirstW(snap, ref pe))
                {
                    do { AddPid(pe.th32ProcessID); }
                    while (NativeMethods.Process32NextW(snap, ref pe));
                }
            }
            finally
            {
                NativeMethods.CloseHandle(snap);
            }
        }
        else
        {
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try { AddPid((uint)p.Id); }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        return map;
    }

    private StealthRule? FindRuleForExe(string exePath, IEnumerable<StealthRule> rules)
    {
        if (string.IsNullOrEmpty(exePath)) return null;
        string norm = NormalizePath(exePath);
        foreach (var r in rules)
        {
            if (string.Equals(NormalizePath(r.ExePath), norm, StringComparison.OrdinalIgnoreCase))
                return r;
        }
        return FindMatchingCompanionRule(norm, rules);
    }

    private static StealthRule? FindMatchingCompanionRule(string candidateExePath, IEnumerable<StealthRule> rules)
    {
        foreach (var r in rules)
        {
            if (!r.IncludeFolderCompanions) continue;
            if (TryGetSafeCompanionFolder(r.ExePath, out string folder) &&
                candidateExePath.StartsWith(folder, StringComparison.OrdinalIgnoreCase))
            {
                return r;
            }
        }
        return null;
    }

    private static bool TryGetSafeCompanionFolder(string ruleExePath, out string folderWithSlash)
    {
        folderWithSlash = "";
        if (string.IsNullOrWhiteSpace(ruleExePath)) return false;
        string? dir = Path.GetDirectoryName(NormalizePath(ruleExePath));
        if (string.IsNullOrWhiteSpace(dir)) return false;

        string full = dir.TrimEnd('\\');
        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');
        if (full.StartsWith(winDir, StringComparison.OrdinalIgnoreCase)) return false;

        string[] forbiddenExact =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles).TrimEnd('\\'),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86).TrimEnd('\\'),
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData).TrimEnd('\\'),
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData).TrimEnd('\\'),
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile).TrimEnd('\\'),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory).TrimEnd('\\'),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs")
        ];

        if (full.Length <= 3) return false;
        if (forbiddenExact.Any(f => !string.IsNullOrEmpty(f) && string.Equals(full, f, StringComparison.OrdinalIgnoreCase)))
            return false;

        int segments = full.Split('\\', StringSplitOptions.RemoveEmptyEntries).Length;
        if (segments < 2) return false;

        folderWithSlash = full + "\\";
        return true;
    }

    private static bool IsProcessHandleElevated(nint hProc)
    {
        if (!NativeMethods.OpenProcessToken(hProc, NativeMethods.TOKEN_QUERY, out nint hTok) || hTok == 0)
            return false;
        try
        {
            return NativeMethods.GetTokenInformation(hTok, NativeMethods.TokenElevation, out int elevated, 4, out _) && elevated != 0;
        }
        finally
        {
            NativeMethods.CloseHandle(hTok);
        }
    }

    private static bool CheckCurrentProcessElevated()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    public static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        try { return Path.GetFullPath(path.Trim()); }
        catch { return path.Trim(); }
    }

    public static string GetFriendlyProductName(string exePath)
    {
        string fallback = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return fallback;
        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            if (!string.IsNullOrWhiteSpace(info.FileDescription))
                return info.FileDescription.Trim();
            if (!string.IsNullOrWhiteSpace(info.ProductName))
                return info.ProductName.Trim();
        }
        catch { }
        return fallback;
    }

    // ========================================================================
    // Configuration Persistence & Clean Shutdown
    // ========================================================================
    private void LoadSettings()
    {
        lock (_configLock)
        {
            _rulesByPath.Clear();
            if (File.Exists(_configPath))
            {
                try
                {
                    var loaded = JsonSerializer.Deserialize<GlobalSettings>(File.ReadAllText(_configPath));
                    if (loaded != null)
                    {
                        _settings = loaded;
                        foreach (var r in _settings.Rules)
                        {
                            r.ExePath = NormalizePath(r.ExePath);
                            if (!string.IsNullOrEmpty(r.ExePath))
                                _rulesByPath[r.ExePath] = r;
                        }
                        return;
                    }
                }
                catch { }
            }
            _settings = new GlobalSettings();
        }
    }

    private void SaveSettingsLocked()
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_configPath)!);
            string tmp = _configPath + "." + Guid.NewGuid().ToString("N")[..8] + ".tmp";
            var opts = new JsonSerializerOptions { WriteIndented = true };
            File.WriteAllText(tmp, JsonSerializer.Serialize(_settings, opts));
            File.Move(tmp, _configPath, true);
        }
        catch { }
    }

    private void RaiseStateChanged()
    {
        try { StateChanged?.Invoke(); } catch { }
    }

    public async Task ShutdownAndRestoreAsync()
    {
        if (_disposed) return;
        _disposed = true;

        _maintenanceTimer?.Dispose();
        if (_hookCreateShow != 0) { NativeMethods.UnhookWinEvent(_hookCreateShow); _hookCreateShow = 0; }
        if (_hookMinForeground != 0) { NativeMethods.UnhookWinEvent(_hookMinForeground); _hookMinForeground = 0; }
        if (_hookSelfWindows != 0) { NativeMethods.UnhookWinEvent(_hookSelfWindows); _hookSelfWindows = 0; }

        _trayService.RestoreAll();
        _audioService.RestoreAll();

        // Signal all active agents to restore windows & unload cleanly
        byte[] detachPayload = BuildCmdFileBytes(MODE_DETACH_UNLOAD, 0, 255, []);
        var pids = _lastSentPayloads.Keys.ToArray();
        foreach (uint pid in pids)
        {
            WriteCmdFileAtomic(pid, detachPayload);
            nint msgHwnd = FindAgentMessageWindow(pid);
            if (msgHwnd != 0)
            {
                NativeMethods.PostMessage(msgHwnd, _wmSyncCmd, 0, 0);
            }
        }

        if (_ctrlBeaconHwnd != 0)
        {
            NativeMethods.DestroyWindow(_ctrlBeaconHwnd);
            _ctrlBeaconHwnd = 0;
        }

        // Wait briefly for agents to complete RestoreAllWindows & FreeLibraryAndExitThread
        for (int i = 0; i < 15; i++)
        {
            if (pids.All(p => !IsAgentConnected(p))) break;
            await Task.Delay(25).ConfigureAwait(false);
        }

        foreach (uint pid in pids) DeleteCmdFile(pid);
        _lastSentPayloads.Clear();
        _cts.Cancel();
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            ShutdownAndRestoreAsync().GetAwaiter().GetResult();
        }
        _cts.Dispose();
    }
}
