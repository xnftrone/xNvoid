using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace XNvoid.Core;

/// <summary>
/// Pure Win32 Shell_NotifyIconW wrapper for xNvoid's own optional tray icon
/// (avoids WinForms dependency and allows capture-excluded WPF tray actions).
/// </summary>
internal sealed class SelfTrayIcon : IDisposable
{
    public const int WM_TRAY_CALLBACK = 0x0400 + 0x255;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint ExtractAssociatedIconW(nint hInst, string lpIconPath, ref ushort lpiIcon);

    private nint _hwnd;
    private nint _hIcon;
    private bool _added;
    private bool _disposed;

    public event Action? LeftClicked;
    public event Action? RightClicked;

    public void Attach(nint windowHandle, string exePath)
    {
        _hwnd = windowHandle;
        if (_hIcon == 0 && !string.IsNullOrEmpty(exePath))
        {
            ushort idx = 0;
            _hIcon = ExtractAssociatedIconW(0, exePath, ref idx);
        }
    }

    public void SetVisible(bool visible, string tooltip = "xNvoid · 录屏全局隐身控制台 (Alt+V)")
    {
        if (_disposed || _hwnd == 0) return;

        var nid = new NOTIFYICONDATAW
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_TIP | (_hIcon != 0 ? NIF_ICON : 0u),
            uCallbackMessage = WM_TRAY_CALLBACK,
            hIcon = _hIcon,
            szTip = tooltip,
            szInfo = "",
            szInfoTitle = ""
        };

        if (visible)
        {
            if (!_added)
                _added = Shell_NotifyIconW(NIM_ADD, ref nid);
            else
                Shell_NotifyIconW(NIM_MODIFY, ref nid);
        }
        else if (_added)
        {
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _added = false;
        }
    }

    public void ProcessWindowMessage(int msg, nint lParam)
    {
        if (msg != WM_TRAY_CALLBACK) return;
        int ev = (int)(lParam & 0xFFFF);
        if (ev is WM_LBUTTONUP or WM_LBUTTONDBLCLK)
            LeftClicked?.Invoke();
        else if (ev == WM_RBUTTONUP)
            RightClicked?.Invoke();
    }

    public void Dispose()
    {
        if (_disposed) return;
        SetVisible(false);
        _disposed = true;
        if (_hIcon != 0)
        {
            NativeMethods.DestroyIcon(_hIcon);
            _hIcon = 0;
        }
    }
}
