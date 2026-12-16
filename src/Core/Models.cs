using System.Text.Json.Serialization;

namespace XNvoid.Core;

public sealed class StealthRule
{
    public string ExePath { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public bool HideTaskbar { get; set; } = true;
    public bool HideSwitcher { get; set; } = true; // Alt+Tab, Win+Tab, Snap Assist
    public bool HideTray { get; set; } = true;     // Taskbar notification tray & balloon popups
    public bool MuteAudio { get; set; } = false;   // CoreAudio WASAPI session mute
    public bool IncludeFolderCompanions { get; set; } = true; // Child/helper EXEs in same app folder (e.g. WeChatAppEx)

    // Optional Ghost Teleprompter / Click-Through Overlay settings
    public bool GhostEnabled { get; set; } = false;
    public bool GhostClickThrough { get; set; } = false;
    public bool GhostTopmost { get; set; } = true;
    public byte GhostOpacity { get; set; } = 215; // 40..255
}

public sealed class GlobalSettings
{
    public bool MasterStealthEnabled { get; set; } = true;
    public bool SelfCaptureExcluded { get; set; } = true;
    public bool SelfHideFromTaskbarAndSwitcher { get; set; } = false;
    public bool SelfHideTrayIcon { get; set; } = false;
    public bool RestoreAllOnExit { get; set; } = true;
    public bool MinimizeToStealthOnClose { get; set; } = false;
    public List<StealthRule> Rules { get; set; } = [];
}

public enum ProtectionState
{
    Unprotected,
    Protected,
    PartialOrPending,
    AccessDeniedRequiresAdmin,
    SavedOffline
}

public sealed record WindowSnapshot(
    nint Handle,
    uint HostPid,
    uint RealPid,
    string Title,
    string ClassName,
    bool IsMinimized,
    uint DisplayAffinity,
    bool ExcludedFromCapture,
    bool HiddenFromAltTab,
    bool SingleWindowTargeted
);

public sealed record AppGroupSnapshot(
    string ExePath,
    string ExeName,
    string DisplayName,
    bool IsSelf,
    bool IsRunning,
    bool Is32Bit,
    bool IsElevated,
    bool AccessDenied,
    bool AgentConnected,
    StealthRule? Rule,
    ProtectionState State,
    WindowSnapshot[] Windows,
    int ProtectedWindowCount,
    int TotalWindowCount
)
{
    [JsonIgnore]
    public bool IsRuleActive => Rule?.Enabled == true;
}
