#define NOMINMAX
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <shellapi.h>

#pragma comment(lib, "user32.lib")
#pragma comment(lib, "gdi32.lib")
#pragma comment(lib, "shell32.lib")

// Real external Win32 target app (compiled as both x64 and x86) for E2E verification:
// - Standard WS_OVERLAPPEDWINDOW with Win11 DWM drop shadow & taskbar button
// - Registers a Shell_NotifyIconW system tray icon
// - On WM_APP + 10: spawns a bright green top-level owned popup/menu window to test 0-frame popup stealth!

static HWND g_popup = nullptr;
static HINSTANCE g_hInst = nullptr;

LRESULT CALLBACK PopupProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_PAINT) {
        PAINTSTRUCT ps;
        HDC dc = BeginPaint(h, &ps);
        HBRUSH br = CreateSolidBrush(RGB(0, 240, 60));
        FillRect(dc, &ps.rcPaint, br);
        DeleteObject(br);
        EndPaint(h, &ps);
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

LRESULT CALLBACK MainProc(HWND h, UINT m, WPARAM w, LPARAM l) {
    if (m == WM_PAINT) {
        PAINTSTRUCT ps;
        HDC dc = BeginPaint(h, &ps);
        HBRUSH br = CreateSolidBrush(RGB(245, 25, 25));
        FillRect(dc, &ps.rcPaint, br);
        DeleteObject(br);
        EndPaint(h, &ps);
        return 0;
    }
    if (m == WM_APP + 10) {
        if (!g_popup || !IsWindow(g_popup)) {
            g_popup = CreateWindowExW(
                WS_EX_TOPMOST, L"XNvoidTestPopupCls", L"XNvoidDynamicPopup",
                WS_POPUP | WS_VISIBLE, 260, 250, 180, 110, h, nullptr, g_hInst, nullptr);
        }
        return (LRESULT)g_popup;
    }
    if (m == WM_DESTROY) {
        NOTIFYICONDATAW nid{sizeof(nid)};
        nid.hWnd = h;
        nid.uID = 77;
        Shell_NotifyIconW(NIM_DELETE, &nid);
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(h, m, w, l);
}

int WINAPI wWinMain(HINSTANCE hInst, HINSTANCE, PWSTR, int) {
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);
    g_hInst = hInst;

    WNDCLASSEXW wc1{sizeof(wc1)};
    wc1.lpfnWndProc = MainProc;
    wc1.hInstance = hInst;
    wc1.lpszClassName = L"XNvoidTestMainCls";
    wc1.hCursor = LoadCursor(nullptr, IDC_ARROW);
    RegisterClassExW(&wc1);

    WNDCLASSEXW wc2{sizeof(wc2)};
    wc2.lpfnWndProc = PopupProc;
    wc2.hInstance = hInst;
    wc2.lpszClassName = L"XNvoidTestPopupCls";
    RegisterClassExW(&wc2);

    const wchar_t* title = (sizeof(void*) == 8) ? L"XNvoid_Target64_Window" : L"XNvoid_Target32_Window";
    HWND hwnd = CreateWindowExW(
        WS_EX_TOPMOST, L"XNvoidTestMainCls", title,
        WS_OVERLAPPEDWINDOW | WS_VISIBLE,
        230, 210, 300, 210,
        nullptr, nullptr, hInst, nullptr);

    NOTIFYICONDATAW nid{sizeof(nid)};
    nid.hWnd = hwnd;
    nid.uID = 77;
    nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
    nid.uCallbackMessage = WM_APP + 50;
    nid.hIcon = LoadIcon(nullptr, IDI_APPLICATION);
    wcscpy_s(nid.szTip, title);
    Shell_NotifyIconW(NIM_ADD, &nid);

    MSG msg;
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        TranslateMessage(&msg);
        DispatchMessageW(&msg);
    }
    return 0;
}
