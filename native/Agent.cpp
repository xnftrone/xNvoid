#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <dwmapi.h>
#include <shobjidl.h>
#include <shellapi.h>
#include <cstdint>
#include <cstring>
#include <cwchar>
#include <vector>
#include <unordered_map>
#include <unordered_set>

#pragma comment(lib, "user32.lib")
#pragma comment(lib, "dwmapi.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "shell32.lib")

// ============================================================================
// xNvoid Native In-Process Stealth Agent (x64 & x86)
// - Lock-free Win32 mutation discipline: g_lock is ONLY held for pure in-memory
//   state reads/writes (<2us), NEVER held across SetWindowLongPtr/SetWindowPos/COM!
// - Zero-frame leak synchronous window hook (WINEVENT_INCONTEXT)
// - Non-flickering Taskbar (ITaskbarList::DeleteTab) & Alt-Tab/SnapAssist stealth
// - Ghost Teleprompter overlay mode (Topmost + Opacity + Click-Through)
// - System Tray balloon (NIF_INFO) & new tray icon suppression via IAT hook
// - Kernel-guaranteed crash recovery via MsgWaitForMultipleObjects(hController)
// ============================================================================

namespace {

constexpr uint32_t MAGIC_CMD = 0x564E5843; // 'CXNV'
constexpr uint32_t PROTO_VER = 2;

#ifndef WDA_NONE
#define WDA_NONE 0x00000000
#endif
#ifndef WDA_MONITOR
#define WDA_MONITOR 0x00000001
#endif
#ifndef WDA_EXCLUDEFROMCAPTURE
#define WDA_EXCLUDEFROMCAPTURE 0x00000011
#endif

enum AgentMode : uint32_t {
    MODE_DISABLED       = 0,
    MODE_ALL_WINDOWS    = 1,
    MODE_SPECIFIC_HWNDS = 2,
    MODE_DETACH_UNLOAD  = 3
};

enum AgentFlags : uint32_t {
    FLAG_HIDE_CAPTURE      = 1u << 0,
    FLAG_HIDE_TASKBAR      = 1u << 1,
    FLAG_HIDE_SWITCHER     = 1u << 2,
    FLAG_HIDE_TRAY         = 1u << 3,
    FLAG_GHOST_ENABLED     = 1u << 4,
    FLAG_GHOST_CLICKTHRU   = 1u << 5,
    FLAG_GHOST_TOPMOST     = 1u << 6,
    FLAG_BRING_TO_FRONT    = 1u << 7
};

#pragma pack(push, 1)
struct CmdFileHeader {
    uint32_t magic;
    uint32_t version;
    uint32_t controllerPid;
    uint32_t mode;
    uint32_t flags;
    uint8_t  opacity;
    uint8_t  reserved[3];
    uint32_t hwndCount;
};
#pragma pack(pop)

struct TrackedWindow {
    HWND     hwnd = nullptr;
    bool     affinityApplied = false;
    bool     dwmSyncedWhileVisible = false;
    bool     taskbarDeleted = false;
    bool     styleModified = false;
    LONG_PTR origExStyle = 0;

    bool     ghostApplied = false;
    bool     origWasLayered = false;
    bool     origWasTransparent = false;
    bool     origWasTopmost = false;
    COLORREF origColorKey = 0;
    BYTE     origAlpha = 255;
    DWORD    origLayeredFlags = 0;
};

struct CachedTrayIcon {
    NOTIFYICONDATAW nid{};
    bool suppressedFromShell = false;
    bool hasVersion = false;
    UINT uVersion = 0;
};

struct ConfigSnapshot {
    AgentMode mode = MODE_DISABLED;
    uint32_t  flags = 0;
    uint8_t   opacity = 220;
    std::unordered_set<uint64_t> targetHwnds;
};

HMODULE          g_hModule = nullptr;
DWORD            g_selfPid = 0;
DWORD            g_controllerPid = 0;
DWORD            g_uiPumpThreadId = 0;
HWND             g_msgHwnd = nullptr;
UINT             g_wmSyncCmd = 0;
wchar_t          g_cmdFilePath[MAX_PATH]{};
volatile LONG    g_shuttingDown = 0;

// g_lock protects ONLY pure in-memory data structures (never held during Win32/COM calls!)
SRWLOCK          g_lock = SRWLOCK_INIT;
AgentMode        g_mode = MODE_DISABLED;
uint32_t         g_flags = 0;
uint8_t          g_opacity = 220;
std::unordered_set<uint64_t> g_targetHwnds;
std::unordered_map<uint64_t, TrackedWindow> g_tracked;

using FnShellNotifyIconW = BOOL(WINAPI*)(DWORD, PNOTIFYICONDATAW);
using FnShellNotifyIconA = BOOL(WINAPI*)(DWORD, PNOTIFYICONDATAA);
FnShellNotifyIconW g_origNotifyW = nullptr;
FnShellNotifyIconA g_origNotifyA = nullptr;

struct IatPatch {
    void** slot = nullptr;
    void*  original = nullptr;
};
std::vector<IatPatch> g_iatPatches;
std::unordered_map<uint64_t, CachedTrayIcon> g_trayCache;

constexpr UINT WM_AGENT_APPLY_NOW  = WM_APP + 0x311;
constexpr UINT WM_AGENT_SHUTDOWN   = WM_APP + 0x312;
constexpr UINT_PTR TIMER_INTEGRITY = 0x771;

uint64_t MakeTrayKey(HWND h, UINT id) {
    return ((uint64_t)(uintptr_t)h << 32) ^ (uint64_t)id;
}

ConfigSnapshot GetConfigSnapshot() {
    ConfigSnapshot snap;
    AcquireSRWLockShared(&g_lock);
    snap.mode = g_mode;
    snap.flags = g_flags;
    snap.opacity = g_opacity;
    snap.targetHwnds = g_targetHwnds;
    ReleaseSRWLockShared(&g_lock);
    return snap;
}

bool IsTransientPopupClass(HWND hwnd) {
    wchar_t cls[64]{};
    if (GetClassNameW(hwnd, cls, 63) <= 0) return false;
    if (wcscmp(cls, L"#32768") == 0) return true;
    if (_wcsicmp(cls, L"ComboLBox") == 0) return true;
    if (_wcsicmp(cls, L"tooltips_class32") == 0) return true;
    if (_wcsicmp(cls, L"IME") == 0) return true;
    if (_wcsicmp(cls, L"MSCTFIME UI") == 0) return true;
    if (_wcsicmp(cls, L"SysShadow") == 0) return true;
    if (wcsstr(cls, L"Popup") != nullptr || wcsstr(cls, L"Tooltip") != nullptr || wcsstr(cls, L"Menu") != nullptr)
        return true;
    return false;
}

bool IsMessageOnlyWindow(HWND hwnd) {
    return GetAncestor(hwnd, GA_PARENT) == HWND_MESSAGE;
}

bool IsTopLevelCandidate(HWND hwnd) {
    if (!hwnd || !IsWindow(hwnd)) return false;
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid != g_selfPid) return false;
    LONG style = GetWindowLongW(hwnd, GWL_STYLE);
    if (style & WS_CHILD) return false;
    if (IsMessageOnlyWindow(hwnd)) return false;
    return true;
}

bool ShouldProtectWindow(HWND hwnd, const ConfigSnapshot& cfg) {
    if (cfg.mode == MODE_DISABLED || cfg.mode == MODE_DETACH_UNLOAD) return false;
    if (cfg.mode == MODE_ALL_WINDOWS) return true;
    if (cfg.mode == MODE_SPECIFIC_HWNDS) {
        HWND cur = hwnd;
        for (int depth = 0; cur && depth < 12; ++depth) {
            if (cfg.targetHwnds.count((uint64_t)(uintptr_t)cur)) return true;
            cur = GetWindow(cur, GW_OWNER);
        }
        if (IsTransientPopupClass(hwnd)) {
            HWND fg = GetForegroundWindow();
            if (fg && cfg.targetHwnds.count((uint64_t)(uintptr_t)fg)) return true;
            GUITHREADINFO gti{sizeof(gti)};
            DWORD tid = GetWindowThreadProcessId(hwnd, nullptr);
            if (GetGUIThreadInfo(tid, &gti)) {
                if (gti.hwndActive && cfg.targetHwnds.count((uint64_t)(uintptr_t)gti.hwndActive)) return true;
                if (gti.hwndFocus && cfg.targetHwnds.count((uint64_t)(uintptr_t)GetAncestor(gti.hwndFocus, GA_ROOT))) return true;
            }
        }
    }
    return false;
}

bool ApplyBestDisplayAffinity(HWND hwnd, bool forceDwmResync = false) {
    DWORD current = WDA_NONE;
    bool hasCurrent = GetWindowDisplayAffinity(hwnd, &current) != FALSE;
    if (!forceDwmResync && hasCurrent && current == WDA_EXCLUDEFROMCAPTURE) {
        return true;
    }
    if (forceDwmResync && hasCurrent && current == WDA_EXCLUDEFROMCAPTURE) {
        // If affinity was set during EVENT_OBJECT_CREATE before DWM CWindowNode attached
        // or before GWL_EXSTYLE mutated, toggling forces DWM to commit the exclusion bit!
        SetWindowDisplayAffinity(hwnd, WDA_NONE);
    }
    if (SetWindowDisplayAffinity(hwnd, WDA_EXCLUDEFROMCAPTURE)) {
        return true;
    }
    if (current != WDA_MONITOR && SetWindowDisplayAffinity(hwnd, WDA_MONITOR)) {
        return true;
    }
    return false;
}

// Unlocked Win32 restoration (MUST be called WITHOUT g_lock held!)
void RestoreSingleWindowUnlocked(TrackedWindow& tw, ITaskbarList* pTaskbar) {
    if (!tw.hwnd || !IsWindow(tw.hwnd)) return;

    if (tw.affinityApplied) {
        SetWindowDisplayAffinity(tw.hwnd, WDA_NONE);
        tw.affinityApplied = false;
    }

    if (tw.ghostApplied) {
        LONG_PTR curEx = GetWindowLongPtrW(tw.hwnd, GWL_EXSTYLE);
        if (!tw.origWasTransparent) curEx &= ~WS_EX_TRANSPARENT;
        else curEx |= WS_EX_TRANSPARENT;

        if (!tw.origWasLayered) {
            curEx &= ~WS_EX_LAYERED;
            SetWindowLongPtrW(tw.hwnd, GWL_EXSTYLE, curEx);
        } else {
            curEx |= WS_EX_LAYERED;
            SetWindowLongPtrW(tw.hwnd, GWL_EXSTYLE, curEx);
            if (tw.origLayeredFlags != 0) {
                SetLayeredWindowAttributes(tw.hwnd, tw.origColorKey, tw.origAlpha, tw.origLayeredFlags);
            }
        }
        SetWindowPos(tw.hwnd, tw.origWasTopmost ? HWND_TOPMOST : HWND_NOTOPMOST,
            0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        tw.ghostApplied = false;
    }

    if (tw.styleModified) {
        LONG_PTR curEx = GetWindowLongPtrW(tw.hwnd, GWL_EXSTYLE);
        curEx &= ~(WS_EX_TOOLWINDOW | WS_EX_APPWINDOW);
        curEx |= (tw.origExStyle & (WS_EX_TOOLWINDOW | WS_EX_APPWINDOW));
        SetWindowLongPtrW(tw.hwnd, GWL_EXSTYLE, curEx);
        SetWindowPos(tw.hwnd, nullptr, 0, 0, 0, 0,
            SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE | SWP_FRAMECHANGED);
        tw.styleModified = false;
    }

    if (tw.taskbarDeleted && pTaskbar) {
        if (IsWindowVisible(tw.hwnd)) {
            pTaskbar->AddTab(tw.hwnd);
        }
        tw.taskbarDeleted = false;
    }
}

// Unlocked Win32 protection (MUST be called WITHOUT g_lock held!)
void ProtectSingleWindowUnlocked(HWND hwnd, const ConfigSnapshot& cfg, ITaskbarList* pTaskbar, bool summonNow) {
    if (!IsTopLevelCandidate(hwnd)) return;

    uint64_t key = (uint64_t)(uintptr_t)hwnd;
    TrackedWindow tw;
    AcquireSRWLockExclusive(&g_lock);
    auto it = g_tracked.find(key);
    if (it != g_tracked.end()) {
        tw = it->second;
    } else {
        tw.hwnd = hwnd;
        g_tracked[key] = tw;
    }
    ReleaseSRWLockExclusive(&g_lock);
    tw.hwnd = hwnd;

    bool isTransient = IsTransientPopupClass(hwnd);
    wchar_t cls[64]{};
    GetClassNameW(hwnd, cls, 63);
    bool isShellInternal = (_wcsicmp(cls, L"IME") == 0 || _wcsicmp(cls, L"MSCTFIME UI") == 0);
    bool visibleNow = IsWindowVisible(hwnd) != FALSE;
    bool exStyleJustChanged = false;

    if (!isShellInternal && !isTransient) {
        // 1. Alt-Tab / Win-Tab / Snap Assist Switcher Hiding (apply BEFORE DWM affinity!)
        if (cfg.flags & FLAG_HIDE_SWITCHER) {
            LONG_PTR curEx = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            if (!tw.styleModified) {
                tw.origExStyle = curEx;
                tw.styleModified = true;
            }
            LONG_PTR desiredEx = (curEx & ~WS_EX_APPWINDOW) | WS_EX_TOOLWINDOW;
            if (curEx != desiredEx) {
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, desiredEx);
                exStyleJustChanged = true;
            }
        } else if (tw.styleModified) {
            LONG_PTR curEx = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            curEx &= ~(WS_EX_TOOLWINDOW | WS_EX_APPWINDOW);
            curEx |= (tw.origExStyle & (WS_EX_TOOLWINDOW | WS_EX_APPWINDOW));
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, curEx);
            tw.styleModified = false;
            exStyleJustChanged = true;
        }

        // 2. Taskbar Button Removal (Zero-flicker via ITaskbarList::DeleteTab)
        if (pTaskbar) {
            if (cfg.flags & FLAG_HIDE_TASKBAR) {
                if (visibleNow && !tw.taskbarDeleted) {
                    pTaskbar->DeleteTab(hwnd);
                    tw.taskbarDeleted = true;
                }
            } else if (tw.taskbarDeleted) {
                if (visibleNow) {
                    pTaskbar->AddTab(hwnd);
                }
                tw.taskbarDeleted = false;
            }
        }

        // 3. Ghost Teleprompter / Click-Through Overlay Mode (apply WS_EX_LAYERED BEFORE DWM affinity!)
        HWND owner = GetWindow(hwnd, GW_OWNER);
        bool eligibleForGhost = visibleNow && (owner == nullptr || cfg.mode == MODE_SPECIFIC_HWNDS);
        if ((cfg.flags & FLAG_GHOST_ENABLED) && eligibleForGhost) {
            LONG_PTR curEx = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            if (!tw.ghostApplied) {
                tw.origWasLayered = (curEx & WS_EX_LAYERED) != 0;
                tw.origWasTransparent = (curEx & WS_EX_TRANSPARENT) != 0;
                tw.origWasTopmost = (curEx & WS_EX_TOPMOST) != 0;
                tw.origLayeredFlags = 0;
                if (tw.origWasLayered) {
                    GetLayeredWindowAttributes(hwnd, &tw.origColorKey, &tw.origAlpha, &tw.origLayeredFlags);
                }
                tw.ghostApplied = true;
            }
            LONG_PTR nextEx = curEx | WS_EX_LAYERED;
            if (cfg.flags & FLAG_GHOST_CLICKTHRU) nextEx |= WS_EX_TRANSPARENT;
            else if (!tw.origWasTransparent) nextEx &= ~WS_EX_TRANSPARENT;

            if (nextEx != curEx) {
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, nextEx);
                exStyleJustChanged = true;
            }
            SetLayeredWindowAttributes(hwnd, 0, cfg.opacity, LWA_ALPHA);
            bool wantTopmost = (cfg.flags & FLAG_GHOST_TOPMOST) != 0;
            bool isTopmost = (GetWindowLongPtrW(hwnd, GWL_EXSTYLE) & WS_EX_TOPMOST) != 0;
            if (wantTopmost != isTopmost) {
                SetWindowPos(hwnd, wantTopmost ? HWND_TOPMOST : (tw.origWasTopmost ? HWND_TOPMOST : HWND_NOTOPMOST),
                    0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            }
        } else if (tw.ghostApplied) {
            LONG_PTR curEx = GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            if (!tw.origWasTransparent) curEx &= ~WS_EX_TRANSPARENT;
            if (!tw.origWasLayered) {
                curEx &= ~WS_EX_LAYERED;
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, curEx);
            } else {
                SetWindowLongPtrW(hwnd, GWL_EXSTYLE, curEx | WS_EX_LAYERED);
                if (tw.origLayeredFlags != 0)
                    SetLayeredWindowAttributes(hwnd, tw.origColorKey, tw.origAlpha, tw.origLayeredFlags);
            }
            SetWindowPos(hwnd, tw.origWasTopmost ? HWND_TOPMOST : HWND_NOTOPMOST,
                0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            tw.ghostApplied = false;
            exStyleJustChanged = true;
        }
    }

    // 4. Capture Exclusion (Always apply/resync AFTER style & layered changes and once window is visible to DWM!)
    if (cfg.flags & FLAG_HIDE_CAPTURE) {
        bool needForceResync = exStyleJustChanged || (visibleNow && !tw.dwmSyncedWhileVisible);
        if (ApplyBestDisplayAffinity(hwnd, needForceResync)) {
            tw.affinityApplied = true;
            if (visibleNow) tw.dwmSyncedWhileVisible = true;
        }
    } else if (tw.affinityApplied) {
        SetWindowDisplayAffinity(hwnd, WDA_NONE);
        tw.affinityApplied = false;
        tw.dwmSyncedWhileVisible = false;
    }

    // 5. Optional one-shot Summon
    if (!isShellInternal && !isTransient && summonNow && visibleNow) {
        if (IsIconic(hwnd)) {
            ShowWindow(hwnd, SW_RESTORE);
        }
        SetWindowPos(hwnd, HWND_TOP, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
        SetForegroundWindow(hwnd);
    }

    AcquireSRWLockExclusive(&g_lock);
    g_tracked[key] = tw;
    ReleaseSRWLockExclusive(&g_lock);
}

// ============================================================================
// Synchronous Zero-Frame WinEvent Callback (Runs IN-CONTEXT on App UI Threads!)
// ============================================================================
void CALLBACK InContextWinEventProc(
    HWINEVENTHOOK /*hook*/, DWORD event, HWND hwnd,
    LONG idObject, LONG idChild, DWORD /*dwEventThread*/, DWORD /*dwmsEventTime*/)
{
    if (InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0) return;
    if (idObject != OBJID_WINDOW || idChild != CHILDID_SELF || !hwnd) return;
    if (event != EVENT_OBJECT_CREATE && event != EVENT_OBJECT_SHOW &&
        event != EVENT_OBJECT_UNCLOAKED && event != EVENT_SYSTEM_MINIMIZEEND) return;

    if (!IsTopLevelCandidate(hwnd)) return;

    ConfigSnapshot cfg = GetConfigSnapshot();
    if (!ShouldProtectWindow(hwnd, cfg)) return;

    uint64_t key = (uint64_t)(uintptr_t)hwnd;
    bool needStyle = ((cfg.flags & FLAG_HIDE_SWITCHER) != 0) && !IsTransientPopupClass(hwnd);
    LONG_PTR curEx = needStyle ? GetWindowLongPtrW(hwnd, GWL_EXSTYLE) : 0;

    if (needStyle) {
        LONG_PTR desiredEx = (curEx & ~WS_EX_APPWINDOW) | WS_EX_TOOLWINDOW;
        if (curEx != desiredEx) {
            SetWindowLongPtrW(hwnd, GWL_EXSTYLE, desiredEx);
        }
    }

    bool affApplied = false;
    if (cfg.flags & FLAG_HIDE_CAPTURE) {
        affApplied = ApplyBestDisplayAffinity(hwnd, event == EVENT_OBJECT_SHOW);
    }

    bool visibleNow = IsWindowVisible(hwnd) != FALSE;
    DWORD pumpTid = 0;
    AcquireSRWLockExclusive(&g_lock);
    TrackedWindow& tw = g_tracked[key];
    tw.hwnd = hwnd;
    tw.taskbarDeleted = false;
    if (event == EVENT_OBJECT_SHOW) tw.dwmSyncedWhileVisible = visibleNow && affApplied;
    if (affApplied) tw.affinityApplied = true;
    if (needStyle && !tw.styleModified) {
        tw.origExStyle = curEx;
        tw.styleModified = true;
    }
    pumpTid = g_uiPumpThreadId;
    ReleaseSRWLockExclusive(&g_lock);

    if (pumpTid != 0) {
        PostThreadMessageW(pumpTid, WM_AGENT_APPLY_NOW, (WPARAM)hwnd, 0);
    }
}

// ============================================================================
// System Tray & Balloon Notification IAT Interception
// ============================================================================
BOOL WINAPI HookedShellNotifyIconW(DWORD dwMessage, PNOTIFYICONDATAW lpData) {
    FnShellNotifyIconW orig = g_origNotifyW ? g_origNotifyW : &Shell_NotifyIconW;
    if (!lpData || InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0) {
        return orig(dwMessage, lpData);
    }

    AcquireSRWLockExclusive(&g_lock);
    bool hideTray = (g_mode != MODE_DISABLED && g_mode != MODE_DETACH_UNLOAD) && ((g_flags & FLAG_HIDE_TRAY) != 0);
    uint64_t key = MakeTrayKey(lpData->hWnd, lpData->uID);

    if (dwMessage == NIM_DELETE) {
        g_trayCache.erase(key);
        ReleaseSRWLockExclusive(&g_lock);
        return orig(dwMessage, lpData);
    }

    if (dwMessage == NIM_ADD || dwMessage == NIM_MODIFY) {
        CachedTrayIcon& entry = g_trayCache[key];
        if (dwMessage == NIM_ADD || entry.nid.cbSize == 0) {
            memset(&entry.nid, 0, sizeof(entry.nid));
            size_t copyBytes = (lpData->cbSize > 0 && lpData->cbSize <= sizeof(NOTIFYICONDATAW))
                ? lpData->cbSize
                : NOTIFYICONDATAW_V1_SIZE;
            memcpy(&entry.nid, lpData, copyBytes);
            entry.nid.cbSize = sizeof(NOTIFYICONDATAW);
            entry.nid.uFlags &= ~NIF_INFO;
        } else {
            entry.nid.hWnd = lpData->hWnd;
            entry.nid.uID = lpData->uID;
            if (lpData->uFlags & NIF_MESSAGE) {
                entry.nid.uCallbackMessage = lpData->uCallbackMessage;
                entry.nid.uFlags |= NIF_MESSAGE;
            }
            if (lpData->uFlags & NIF_ICON) {
                entry.nid.hIcon = lpData->hIcon;
                entry.nid.uFlags |= NIF_ICON;
            }
            if (lpData->uFlags & NIF_TIP) {
                wcsncpy_s(entry.nid.szTip, lpData->szTip, _TRUNCATE);
                entry.nid.uFlags |= NIF_TIP;
            }
            if (lpData->uFlags & NIF_GUID) {
                entry.nid.guidItem = lpData->guidItem;
                entry.nid.uFlags |= NIF_GUID;
            }
        }

        if (hideTray) {
            bool hasFullMeta = (dwMessage == NIM_ADD) || ((entry.nid.uFlags & NIF_MESSAGE) != 0);
            if (hasFullMeta) {
                if (!entry.suppressedFromShell) {
                    NOTIFYICONDATAW del{};
                    del.cbSize = sizeof(del);
                    del.hWnd = lpData->hWnd;
                    del.uID = lpData->uID;
                    if (lpData->uFlags & NIF_GUID) {
                        del.uFlags = NIF_GUID;
                        del.guidItem = lpData->guidItem;
                    }
                    entry.suppressedFromShell = true;
                    ReleaseSRWLockExclusive(&g_lock);
                    orig(NIM_DELETE, &del);
                    return TRUE;
                }
                entry.suppressedFromShell = true;
                ReleaseSRWLockExclusive(&g_lock);
                return TRUE;
            } else if (lpData->uFlags & NIF_INFO) {
                NOTIFYICONDATAW clean{};
                size_t copyBytes = (lpData->cbSize > 0 && lpData->cbSize <= sizeof(NOTIFYICONDATAW))
                    ? lpData->cbSize
                    : NOTIFYICONDATAW_V1_SIZE;
                memcpy(&clean, lpData, copyBytes);
                clean.uFlags &= ~NIF_INFO;
                ReleaseSRWLockExclusive(&g_lock);
                if ((clean.uFlags & (NIF_ICON | NIF_TIP | NIF_STATE | NIF_MESSAGE)) == 0) {
                    return TRUE;
                }
                return orig(dwMessage, &clean);
            }
        }
    } else if (dwMessage == NIM_SETVERSION) {
        CachedTrayIcon& entry = g_trayCache[key];
        entry.hasVersion = true;
        entry.uVersion = lpData->uVersion;
        if (hideTray && entry.suppressedFromShell) {
            ReleaseSRWLockExclusive(&g_lock);
            return TRUE;
        }
    }
    ReleaseSRWLockExclusive(&g_lock);
    return orig(dwMessage, lpData);
}

BOOL WINAPI HookedShellNotifyIconA(DWORD dwMessage, PNOTIFYICONDATAA lpData) {
    FnShellNotifyIconA orig = g_origNotifyA ? g_origNotifyA : &Shell_NotifyIconA;
    if (!lpData || InterlockedCompareExchange(&g_shuttingDown, 0, 0) != 0) {
        return orig(dwMessage, lpData);
    }

    AcquireSRWLockShared(&g_lock);
    bool hideTray = (g_mode != MODE_DISABLED && g_mode != MODE_DETACH_UNLOAD) && ((g_flags & FLAG_HIDE_TRAY) != 0);
    ReleaseSRWLockShared(&g_lock);

    if (!hideTray) {
        return orig(dwMessage, lpData);
    }

    NOTIFYICONDATAW wide{};
    wide.cbSize = sizeof(wide);
    wide.hWnd = lpData->hWnd;
    wide.uID = lpData->uID;
    wide.uFlags = lpData->uFlags & ~NIF_INFO;
    wide.uCallbackMessage = lpData->uCallbackMessage;
    wide.hIcon = lpData->hIcon;
    if (lpData->uFlags & NIF_TIP) {
        MultiByteToWideChar(CP_ACP, 0, lpData->szTip, -1, wide.szTip, 128);
    }
    return HookedShellNotifyIconW(dwMessage, &wide);
}

void PatchModuleIat(HMODULE hMod) {
    if (!hMod || hMod == g_hModule) return;
    auto base = reinterpret_cast<uint8_t*>(hMod);

    MEMORY_BASIC_INFORMATION mbi{};
    if (VirtualQuery(base, &mbi, sizeof(mbi)) == 0 || mbi.State != MEM_COMMIT) return;

    auto dos = reinterpret_cast<PIMAGE_DOS_HEADER>(base);
    if (dos->e_magic != IMAGE_DOS_SIGNATURE) return;
    auto nt = reinterpret_cast<PIMAGE_NT_HEADERS>(base + dos->e_lfanew);
    if (nt->Signature != IMAGE_NT_SIGNATURE) return;

    auto& dir = nt->OptionalHeader.DataDirectory[IMAGE_DIRECTORY_ENTRY_IMPORT];
    if (dir.VirtualAddress == 0 || dir.Size == 0) return;

    auto imp = reinterpret_cast<PIMAGE_IMPORT_DESCRIPTOR>(base + dir.VirtualAddress);
    for (; imp->Name != 0; ++imp) {
        const char* dllName = reinterpret_cast<const char*>(base + imp->Name);
        if (_stricmp(dllName, "shell32.dll") != 0) continue;

        auto origThunk = imp->OriginalFirstThunk
            ? reinterpret_cast<PIMAGE_THUNK_DATA>(base + imp->OriginalFirstThunk)
            : nullptr;
        auto iatThunk = reinterpret_cast<PIMAGE_THUNK_DATA>(base + imp->FirstThunk);
        if (!origThunk || !iatThunk) continue;

        for (; origThunk->u1.AddressOfData != 0; ++origThunk, ++iatThunk) {
            if (IMAGE_SNAP_BY_ORDINAL(origThunk->u1.Ordinal)) continue;
            auto byName = reinterpret_cast<PIMAGE_IMPORT_BY_NAME>(base + origThunk->u1.AddressOfData);
            const char* fnName = reinterpret_cast<const char*>(byName->Name);

            void* replacement = nullptr;
            if (strcmp(fnName, "Shell_NotifyIconW") == 0) replacement = reinterpret_cast<void*>(&HookedShellNotifyIconW);
            else if (strcmp(fnName, "Shell_NotifyIconA") == 0) replacement = reinterpret_cast<void*>(&HookedShellNotifyIconA);
            if (!replacement) continue;

            void** slot = reinterpret_cast<void**>(&iatThunk->u1.Function);
            if (*slot == replacement) continue;

            DWORD oldProt = 0;
            if (VirtualProtect(slot, sizeof(void*), PAGE_READWRITE, &oldProt)) {
                void* prev = InterlockedExchangePointer(slot, replacement);
                DWORD dummy = 0;
                VirtualProtect(slot, sizeof(void*), oldProt, &dummy);
                g_iatPatches.push_back({slot, prev});
            }
        }
    }
}

void InstallTrayHooks() {
    HMODULE hShell32 = GetModuleHandleW(L"shell32.dll");
    if (!hShell32) hShell32 = LoadLibraryW(L"shell32.dll");
    if (hShell32) {
        g_origNotifyW = reinterpret_cast<FnShellNotifyIconW>(GetProcAddress(hShell32, "Shell_NotifyIconW"));
        g_origNotifyA = reinterpret_cast<FnShellNotifyIconA>(GetProcAddress(hShell32, "Shell_NotifyIconA"));
    }

    HMODULE mods[256]{};
    using FnEnumMods = BOOL(WINAPI*)(HANDLE, HMODULE*, DWORD, LPDWORD);
    auto fnEnum = reinterpret_cast<FnEnumMods>(GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "K32EnumProcessModules"));
    DWORD needed = 0;
    if (fnEnum && fnEnum(GetCurrentProcess(), mods, sizeof(mods), &needed)) {
        size_t count = needed / sizeof(HMODULE);
        if (count > 256) count = 256;
        wchar_t sysDir[MAX_PATH]{};
        GetSystemDirectoryW(sysDir, MAX_PATH);
        size_t sysLen = wcslen(sysDir);

        for (size_t i = 0; i < count; ++i) {
            if (mods[i] == g_hModule) continue;
            wchar_t path[MAX_PATH]{};
            if (GetModuleFileNameW(mods[i], path, MAX_PATH) == 0) continue;
            if (_wcsnicmp(path, sysDir, sysLen) == 0) continue;
            if (wcsstr(path, L"\\Windows\\SysWOW64\\") != nullptr) continue;
            PatchModuleIat(mods[i]);
        }
    } else {
        PatchModuleIat(GetModuleHandleW(nullptr));
    }
}

void RemoveTrayHooks() {
    for (auto it = g_iatPatches.rbegin(); it != g_iatPatches.rend(); ++it) {
        DWORD oldProt = 0;
        if (VirtualProtect(it->slot, sizeof(void*), PAGE_READWRITE, &oldProt)) {
            InterlockedExchangePointer(it->slot, it->original);
            DWORD dummy = 0;
            VirtualProtect(it->slot, sizeof(void*), oldProt, &dummy);
        }
    }
    g_iatPatches.clear();
}

void RestoreSuppressedTrayIconsUnlocked() {
    std::vector<CachedTrayIcon> toRestore;
    AcquireSRWLockExclusive(&g_lock);
    for (auto& kv : g_trayCache) {
        if (kv.second.suppressedFromShell) {
            toRestore.push_back(kv.second);
            kv.second.suppressedFromShell = false;
        }
    }
    ReleaseSRWLockExclusive(&g_lock);

    FnShellNotifyIconW orig = g_origNotifyW ? g_origNotifyW : &Shell_NotifyIconW;
    for (auto& entry : toRestore) {
        if (IsWindow(entry.nid.hWnd)) {
            orig(NIM_ADD, &entry.nid);
            if (entry.hasVersion) {
                NOTIFYICONDATAW ver = entry.nid;
                ver.uVersion = entry.uVersion;
                orig(NIM_SETVERSION, &ver);
            }
        }
    }
}

// ============================================================================
// Lock-Free Reconcile Sweep & Configuration Sync
// ============================================================================
struct EnumCtx {
    std::vector<HWND> windows;
};

BOOL CALLBACK CollectProcWindows(HWND hwnd, LPARAM lParam) {
    DWORD pid = 0;
    GetWindowThreadProcessId(hwnd, &pid);
    if (pid == g_selfPid) {
        reinterpret_cast<EnumCtx*>(lParam)->windows.push_back(hwnd);
    }
    return TRUE;
}

void ReconcileAllWindows(ITaskbarList* pTaskbar, bool summonNow, uint32_t& outProtected, uint32_t& outSuppressedTray) {
    EnumCtx ctx;
    EnumWindows(CollectProcWindows, reinterpret_cast<LPARAM>(&ctx));

    ConfigSnapshot cfg = GetConfigSnapshot();

    // Prune destroyed windows under short lock
    AcquireSRWLockExclusive(&g_lock);
    for (auto it = g_tracked.begin(); it != g_tracked.end(); ) {
        if (!IsWindow(it->second.hwnd)) it = g_tracked.erase(it);
        else ++it;
    }
    ReleaseSRWLockExclusive(&g_lock);

    for (HWND hwnd : ctx.windows) {
        if (!IsTopLevelCandidate(hwnd)) continue;
        if (ShouldProtectWindow(hwnd, cfg)) {
            ProtectSingleWindowUnlocked(hwnd, cfg, pTaskbar, summonNow);
        } else {
            uint64_t key = (uint64_t)(uintptr_t)hwnd;
            TrackedWindow toRestore{};
            bool found = false;
            AcquireSRWLockExclusive(&g_lock);
            auto it = g_tracked.find(key);
            if (it != g_tracked.end()) {
                toRestore = it->second;
                g_tracked.erase(it);
                found = true;
            }
            ReleaseSRWLockExclusive(&g_lock);

            if (found) {
                RestoreSingleWindowUnlocked(toRestore, pTaskbar);
            }
        }
    }

    bool hideTray = (cfg.mode != MODE_DISABLED && cfg.mode != MODE_DETACH_UNLOAD) && ((cfg.flags & FLAG_HIDE_TRAY) != 0);
    if (!hideTray) {
        RestoreSuppressedTrayIconsUnlocked();
    }

    uint32_t protCount = 0;
    uint32_t trayCount = 0;
    AcquireSRWLockShared(&g_lock);
    for (auto& kv : g_tracked) {
        if (kv.second.affinityApplied) protCount++;
    }
    for (auto& kv : g_trayCache) {
        if (kv.second.suppressedFromShell) trayCount++;
    }
    ReleaseSRWLockShared(&g_lock);

    outProtected = protCount;
    outSuppressedTray = trayCount;
}

void RestoreAllWindows(ITaskbarList* pTaskbar) {
    std::vector<TrackedWindow> allTracked;
    AcquireSRWLockExclusive(&g_lock);
    g_mode = MODE_DISABLED;
    g_flags = 0;
    for (auto& kv : g_tracked) {
        allTracked.push_back(kv.second);
    }
    g_tracked.clear();
    ReleaseSRWLockExclusive(&g_lock);

    for (auto& tw : allTracked) {
        RestoreSingleWindowUnlocked(tw, pTaskbar);
    }
    RestoreSuppressedTrayIconsUnlocked();
}

bool ResolveCmdFilePath() {
    wchar_t modPath[MAX_PATH]{};
    if (GetModuleFileNameW(g_hModule, modPath, MAX_PATH) == 0) return false;
    wchar_t* slash1 = wcsrchr(modPath, L'\\');
    if (!slash1) return false;
    *slash1 = L'\0';
    wchar_t* slash2 = wcsrchr(modPath, L'\\');
    if (!slash2) return false;
    *slash2 = L'\0';
    wchar_t* slash3 = wcsrchr(modPath, L'\\');
    if (!slash3) return false;
    *slash3 = L'\0';

    swprintf_s(g_cmdFilePath, L"%s\\ipc\\cmd-%lu.bin", modPath, g_selfPid);
    return true;
}

bool ReloadConfigFromDisk(bool& outSummon) {
    outSummon = false;
    HANDLE hf = INVALID_HANDLE_VALUE;
    for (int retry = 0; retry < 5; ++retry) {
        hf = CreateFileW(g_cmdFilePath, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE,
            nullptr, OPEN_EXISTING, FILE_ATTRIBUTE_NORMAL, nullptr);
        if (hf != INVALID_HANDLE_VALUE) break;
        Sleep(10);
    }
    if (hf == INVALID_HANDLE_VALUE) return true;

    DWORD fileSize = GetFileSize(hf, nullptr);
    if (fileSize < sizeof(CmdFileHeader) || fileSize > 65536) {
        CloseHandle(hf);
        return true;
    }

    std::vector<uint8_t> buf(fileSize);
    DWORD got = 0;
    bool ok = ReadFile(hf, buf.data(), fileSize, &got, nullptr) && got == fileSize;
    CloseHandle(hf);
    if (!ok) return true;

    const auto* hdr = reinterpret_cast<const CmdFileHeader*>(buf.data());
    if (hdr->magic != MAGIC_CMD || hdr->version != PROTO_VER) return true;

    if (hdr->mode == MODE_DETACH_UNLOAD) {
        return false;
    }

    size_t maxHwnds = (fileSize - sizeof(CmdFileHeader)) / sizeof(uint64_t);
    size_t count = hdr->hwndCount <= maxHwnds ? hdr->hwndCount : maxHwnds;
    const auto* hwndsPtr = reinterpret_cast<const uint64_t*>(buf.data() + sizeof(CmdFileHeader));

    outSummon = (hdr->flags & FLAG_BRING_TO_FRONT) != 0;

    AcquireSRWLockExclusive(&g_lock);
    if (hdr->controllerPid != 0) g_controllerPid = hdr->controllerPid;
    g_mode = static_cast<AgentMode>(hdr->mode);
    g_flags = hdr->flags & ~FLAG_BRING_TO_FRONT;
    g_opacity = hdr->opacity < 40 ? 40 : hdr->opacity;
    g_targetHwnds.clear();
    for (size_t i = 0; i < count; ++i) {
        g_targetHwnds.insert(hwndsPtr[i]);
    }
    ReleaseSRWLockExclusive(&g_lock);
    return true;
}

bool IsControllerStillAlive(HANDLE hControllerSync) {
    if (hControllerSync != nullptr) {
        return WaitForSingleObject(hControllerSync, 0) == WAIT_TIMEOUT;
    }
    if (g_controllerPid == 0) return true;
    wchar_t ctrlBeacon[64]{};
    swprintf_s(ctrlBeacon, L"xNvoid.Ctrl.%lu", g_controllerPid);
    return FindWindowExW(HWND_MESSAGE, nullptr, nullptr, ctrlBeacon) != nullptr;
}

LRESULT CALLBACK AgentMsgWndProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == g_wmSyncCmd && g_wmSyncCmd != 0) {
        PostThreadMessageW(g_uiPumpThreadId, g_wmSyncCmd, w, l);
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

DWORD WINAPI AgentMainThreadProc(LPVOID /*param*/) {
    g_selfPid = GetCurrentProcessId();
    if (!ResolveCmdFilePath()) {
        FreeLibraryAndExitThread(g_hModule, 1);
        return 1;
    }

    g_wmSyncCmd = RegisterWindowMessageW(L"xNvoid.Agent.Sync.v2");

    MSG msg{};
    PeekMessageW(&msg, nullptr, WM_USER, WM_USER, PM_NOREMOVE);

    AcquireSRWLockExclusive(&g_lock);
    g_uiPumpThreadId = GetCurrentThreadId();
    ReleaseSRWLockExclusive(&g_lock);

    bool initialSummon = false;
    if (!ReloadConfigFromDisk(initialSummon)) {
        FreeLibraryAndExitThread(g_hModule, 0);
        return 0;
    }

    WNDCLASSEXW wc{sizeof(wc)};
    wc.lpfnWndProc = AgentMsgWndProc;
    wc.hInstance = g_hModule;
    wc.lpszClassName = L"xNvoidAgentMsgCls";
    RegisterClassExW(&wc);

    wchar_t wndTitle[64]{};
    swprintf_s(wndTitle, L"xNvoid.Agent.%lu", g_selfPid);
    g_msgHwnd = CreateWindowExW(0, L"xNvoidAgentMsgCls", wndTitle, 0, 0, 0, 0, 0, HWND_MESSAGE, nullptr, g_hModule, nullptr);

    HANDLE hControllerSync = nullptr;
    if (g_controllerPid != 0) {
        hControllerSync = OpenProcess(SYNCHRONIZE, FALSE, g_controllerPid);
    }

    HRESULT hrCom = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    ITaskbarList* pTaskbar = nullptr;
    if (SUCCEEDED(CoCreateInstance(CLSID_TaskbarList, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&pTaskbar))) && pTaskbar) {
        pTaskbar->HrInit();
    }

    InstallTrayHooks();

    HWINEVENTHOOK hHookCreate = SetWinEventHook(
        EVENT_OBJECT_CREATE, EVENT_OBJECT_SHOW,
        g_hModule, InContextWinEventProc,
        g_selfPid, 0, WINEVENT_INCONTEXT);

    HWINEVENTHOOK hHookCloak = SetWinEventHook(
        EVENT_OBJECT_CLOAKED, EVENT_OBJECT_UNCLOAKED,
        g_hModule, InContextWinEventProc,
        g_selfPid, 0, WINEVENT_INCONTEXT);

    HWINEVENTHOOK hHookMin = SetWinEventHook(
        EVENT_SYSTEM_MINIMIZEEND, EVENT_SYSTEM_MINIMIZEEND,
        g_hModule, InContextWinEventProc,
        g_selfPid, 0, WINEVENT_INCONTEXT);

    {
        uint32_t protCount = 0, trayCount = 0;
        ReconcileAllWindows(pTaskbar, initialSummon, protCount, trayCount);
        if (g_msgHwnd) {
            SetPropW(g_msgHwnd, L"xNvoid.Prot", reinterpret_cast<HANDLE>(static_cast<uintptr_t>(protCount)));
            SetPropW(g_msgHwnd, L"xNvoid.Ready", reinterpret_cast<HANDLE>(static_cast<uintptr_t>(1)));
        }
    }

    UINT_PTR timerId = SetTimer(nullptr, TIMER_INTEGRITY, 300, nullptr);

    bool running = true;
    while (running) {
        DWORD nCount = hControllerSync ? 1 : 0;
        DWORD waitRes = MsgWaitForMultipleObjects(
            nCount, hControllerSync ? &hControllerSync : nullptr, FALSE, 350, QS_ALLINPUT);

        if (hControllerSync && waitRes == WAIT_OBJECT_0) {
            break;
        }
        if (!IsControllerStillAlive(hControllerSync)) {
            break;
        }

        while (PeekMessageW(&msg, nullptr, 0, 0, PM_REMOVE)) {
            if (msg.message == WM_QUIT || msg.message == WM_AGENT_SHUTDOWN) {
                running = false;
                break;
            }
            if (msg.message == g_wmSyncCmd && g_wmSyncCmd != 0) {
                bool summon = (msg.lParam == 1);
                bool fileSummon = false;
                if (!ReloadConfigFromDisk(fileSummon)) {
                    running = false;
                    break;
                }
                uint32_t protCount = 0, trayCount = 0;
                ReconcileAllWindows(pTaskbar, summon || fileSummon, protCount, trayCount);
                if (g_msgHwnd) {
                    SetPropW(g_msgHwnd, L"xNvoid.Prot", reinterpret_cast<HANDLE>(static_cast<uintptr_t>(protCount)));
                }
                continue;
            }
            if (msg.message == WM_AGENT_APPLY_NOW || msg.message == WM_TIMER) {
                if (!IsControllerStillAlive(hControllerSync)) {
                    running = false;
                    break;
                }
                uint32_t protCount = 0, trayCount = 0;
                ReconcileAllWindows(pTaskbar, false, protCount, trayCount);
                if (g_msgHwnd) {
                    SetPropW(g_msgHwnd, L"xNvoid.Prot", reinterpret_cast<HANDLE>(static_cast<uintptr_t>(protCount)));
                }
                continue;
            }
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }

    InterlockedExchange(&g_shuttingDown, 1);
    if (timerId) KillTimer(nullptr, timerId);

    if (hHookCreate) UnhookWinEvent(hHookCreate);
    if (hHookCloak) UnhookWinEvent(hHookCloak);
    if (hHookMin) UnhookWinEvent(hHookMin);

    RemoveTrayHooks();
    RestoreAllWindows(pTaskbar);

    if (g_msgHwnd) {
        RemovePropW(g_msgHwnd, L"xNvoid.Prot");
        RemovePropW(g_msgHwnd, L"xNvoid.Ready");
        DestroyWindow(g_msgHwnd);
        g_msgHwnd = nullptr;
    }
    UnregisterClassW(L"xNvoidAgentMsgCls", g_hModule);

    if (pTaskbar) pTaskbar->Release();
    if (SUCCEEDED(hrCom)) CoUninitialize();
    if (hControllerSync) CloseHandle(hControllerSync);

    Sleep(35);
    FreeLibraryAndExitThread(g_hModule, 0);
    return 0;
}

} // namespace

BOOL APIENTRY DllMain(HMODULE hModule, DWORD ul_reason_for_call, LPVOID lpReserved) {
    if (ul_reason_for_call == DLL_PROCESS_ATTACH) {
        g_hModule = hModule;
        DisableThreadLibraryCalls(hModule);
        HANDLE hThread = CreateThread(nullptr, 0, AgentMainThreadProc, nullptr, 0, nullptr);
        if (hThread) CloseHandle(hThread);
    } else if (ul_reason_for_call == DLL_PROCESS_DETACH) {
        if (lpReserved != nullptr) {
            g_shuttingDown = 1;
        }
    }
    return TRUE;
}
