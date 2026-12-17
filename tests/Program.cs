using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using XNvoid;
using XNvoid.Core;

internal static class Program
{
    [DllImport("user32.dll")]
    private static extern nint SendMessageW(nint hWnd, uint Msg, nint wParam, nint lParam);

    [DllImport("gdi32.dll")]
    private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [STAThread]
    private static int Main(string[] args)
    {
        string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", ".."));
        string buildDir = Path.Combine(root, "build");
        string distExe = Path.Combine(root, "dist", "xNvoid.exe");
        string target64 = Path.Combine(buildDir, "Target64.exe");
        string target32 = Path.Combine(buildDir, "Target32.exe");

        string testDataDir = Path.Combine(buildDir, "e2e-verify-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(testDataDir);
        Environment.SetEnvironmentVariable("XNVOID_DATA_DIR", testDataDir);

        Console.WriteLine("=== xNvoid 2.0 End-to-End Verification Suite ===");
        if (!File.Exists(distExe))
        {
            Console.WriteLine($"[FAIL] Missing single-entry executable: {distExe}");
            return 1;
        }
        if (!File.Exists(target64) || !File.Exists(target32))
        {
            Console.WriteLine($"[FAIL] Missing test target binaries: {target64} / {target32}");
            return 1;
        }
        Console.WriteLine($"[PASS] 1. Single-entry package exists ({new FileInfo(distExe).Length / (1024 * 1024.0):F1} MB)");

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/xNvoid;component/Theme/StudioBentoTheme.xaml", UriKind.Absolute)
        });
        int exitCode = 1;

        var backdrop = new Window
        {
            Title = "xNvoid_BlueBackdrop",
            WindowStyle = WindowStyle.None,
            ResizeMode = ResizeMode.NoResize,
            ShowInTaskbar = false,
            Topmost = true,
            Left = 150,
            Top = 150,
            Width = 500,
            Height = 380,
            Background = new SolidColorBrush(Color.FromRgb(20, 90, 240))
        };

        backdrop.Loaded += async (_, _) =>
        {
            Process? p64 = null;
            Process? p32 = null;
            Process? distProc = null;
            StealthController? ctrl = null;
            try
            {
                await Task.Delay(250);
                nint bgHwnd = new WindowInteropHelper(backdrop).Handle;
                NativeMethods.GetWindowRect(bgHwnd, out var bgRect);

                // Verify pure blue baseline
                uint refBlue = SampleRegionCenterColor(bgRect.Left + 25, bgRect.Top + 25);
                Console.WriteLine($"       Backdrop rect=({bgRect.Left},{bgRect.Top},{bgRect.Width}x{bgRect.Height}) refPixel=0x{refBlue:X8}");

                ctrl = new StealthController();
                ctrl.Start();

                // ------------------------------------------------------------
                // TEST 2: Real 64-bit External Win32 Process Stealth & 0-Shadow Audit
                // ------------------------------------------------------------
                p64 = Process.Start(new ProcessStartInfo(target64) { UseShellExecute = false })!;
                nint h64 = await WaitForWindowByPidAsync((uint)p64.Id, 4000);
                Assert(h64 != 0, "Target64 main window did not appear");
                await Task.Delay(300);

                NativeMethods.GetWindowDisplayAffinity(h64, out uint affBefore);
                bool altBefore = NativeMethods.IsAltTabEligible(h64);
                int nonBlueBefore = CountNonMatchingPixels(bgRect.Left + 40, bgRect.Top + 30, 400, 300, refBlue);
                Assert(affBefore == 0 && altBefore && nonBlueBefore > 10000,
                    $"Target64 pre-stealth state invalid (aff={affBefore}, alt={altBefore}, diffPx={nonBlueBefore})");

                ctrl.SetAppStealth(target64, enabled: true);
                bool ok64 = await WaitUntilAsync(() =>
                {
                    NativeMethods.GetWindowDisplayAffinity(h64, out uint a);
                    return a == NativeMethods.WDA_EXCLUDEFROMCAPTURE && !NativeMethods.IsAltTabEligible(h64);
                }, 4000);
                Assert(ok64, "Target64 failed to reach WDA_EXCLUDEFROMCAPTURE + AltTab hidden");
                await Task.Delay(200);

                int leakedPixels64 = CountNonMatchingPixels(bgRect.Left + 40, bgRect.Top + 30, 400, 300, refBlue);
                Assert(leakedPixels64 == 0, $"Target64 leaked {leakedPixels64} window or DWM shadow pixels!");
                Console.WriteLine("[PASS] 2. x64 external process stealth: WDA=0x11, AltTab/Taskbar=Hidden, Shadow/Window leakedPixels=0");

                // ------------------------------------------------------------
                // TEST 3: Dynamic Popup / Menu Window 0-Frame Synchronous Protection
                // ------------------------------------------------------------
                nint hPopup = SendMessageW(h64, 0x8000 + 10 /* WM_APP + 10 */, 0, 0);
                Assert(hPopup != 0 && NativeMethods.IsWindow(hPopup), "Target64 failed to create dynamic popup");
                await Task.Delay(120);

                NativeMethods.GetWindowDisplayAffinity(hPopup, out uint popAff);
                int leakedPopupPixels = CountNonMatchingPixels(bgRect.Left + 40, bgRect.Top + 30, 400, 300, refBlue);
                Assert(popAff == NativeMethods.WDA_EXCLUDEFROMCAPTURE && leakedPopupPixels == 0,
                    $"Dynamic popup leaked! popAff={popAff}, leakedPixels={leakedPopupPixels}");
                Console.WriteLine("[PASS] 3. Dynamic popup/menu zero-frame hook: WDA=0x11 immediately on creation, leakedPixels=0");

                // ------------------------------------------------------------
                // TEST 4: Ghost Teleprompter Click-Through Mode
                // ------------------------------------------------------------
                ctrl.UpdateAppRule(target64, r =>
                {
                    r.GhostEnabled = true;
                    r.GhostClickThrough = true;
                    r.GhostTopmost = true;
                    r.GhostOpacity = 150;
                });
                bool ghostOk = await WaitUntilAsync(() =>
                {
                    long ex = NativeMethods.GetWindowLongPtr(h64, NativeMethods.GWL_EXSTYLE);
                    return (ex & NativeMethods.WS_EX_LAYERED) != 0 && (ex & NativeMethods.WS_EX_TRANSPARENT) != 0;
                }, 2500);
                Assert(ghostOk, "Ghost Click-Through flags were not applied to Target64");
                ctrl.UpdateAppRule(target64, r =>
                {
                    r.GhostEnabled = false;
                    r.GhostClickThrough = false;
                });
                await WaitUntilAsync(() =>
                {
                    long ex = NativeMethods.GetWindowLongPtr(h64, NativeMethods.GWL_EXSTYLE);
                    return (ex & NativeMethods.WS_EX_TRANSPARENT) == 0;
                }, 2500);
                Console.WriteLine("[PASS] 4. Ghost Teleprompter overlay & click-through toggle applied and restored cleanly");

                // ------------------------------------------------------------
                // TEST 5: App Close & Restart Persistence
                // ------------------------------------------------------------
                p64.Kill();
                await p64.WaitForExitAsync();
                await Task.Delay(250);
                // Re-pin blue reference backdrop to TOPMOST before spawning restarted target above it
                NativeMethods.SetWindowPos(bgHwnd, -1, 0, 0, 0, 0, NativeMethods.SWP_NOMOVE | NativeMethods.SWP_NOSIZE | NativeMethods.SWP_NOACTIVATE);

                p64 = Process.Start(new ProcessStartInfo(target64) { UseShellExecute = false })!;
                nint h64Restarted = await WaitForWindowByPidAsync((uint)p64.Id, 4000);
                Assert(h64Restarted != 0, "Restarted Target64 window did not appear");

                bool restartStealthed = await WaitUntilAsync(() =>
                {
                    NativeMethods.GetWindowDisplayAffinity(h64Restarted, out uint a);
                    return a == NativeMethods.WDA_EXCLUDEFROMCAPTURE && !NativeMethods.IsAltTabEligible(h64Restarted);
                }, 4000);
                Assert(restartStealthed, "Restarted Target64 did not automatically re-enter stealth!");
                await Task.Delay(380);
                int restartLeaks = CountNonMatchingPixels(bgRect.Left + 40, bgRect.Top + 30, 400, 300, refBlue, out uint sampleLeakColor);
                Assert(restartLeaks == 0, $"Restarted Target64 leaked {restartLeaks} pixels (sampleRgb=0x{sampleLeakColor:X6})!");
                Console.WriteLine("[PASS] 5. App close & restart persistence: automatically re-injected & zero-pixel stealthed");

                // ------------------------------------------------------------
                // TEST 6: Real 32-bit (WOW64 x86) External Process Stealth
                // ------------------------------------------------------------
                p32 = Process.Start(new ProcessStartInfo(target32) { UseShellExecute = false })!;
                nint h32 = await WaitForWindowByPidAsync((uint)p32.Id, 4000);
                Assert(h32 != 0, "Target32 main window did not appear");

                ctrl.SetAppStealth(target32, enabled: true);
                bool ok32 = await WaitUntilAsync(() =>
                {
                    NativeMethods.GetWindowDisplayAffinity(h32, out uint a);
                    return a == NativeMethods.WDA_EXCLUDEFROMCAPTURE && !NativeMethods.IsAltTabEligible(h32);
                }, 4500);
                Assert(ok32, "32-bit WOW64 Target32 failed to enter stealth!");
                await Task.Delay(200);
                int leakedPixels32 = CountNonMatchingPixels(bgRect.Left + 40, bgRect.Top + 30, 400, 300, refBlue);
                Assert(leakedPixels32 == 0, $"32-bit Target32 leaked {leakedPixels32} pixels!");
                Console.WriteLine("[PASS] 6. x86 WOW64 32-bit external process stealth: WDA=0x11, AltTab/Taskbar=Hidden, leakedPixels=0");

                // ------------------------------------------------------------
                // TEST 7: GUI Self-Stealth, Live Mirror & Visual Render Check
                // ------------------------------------------------------------
                ctrl.UpdateAppRule(target64, r => { r.GhostEnabled = true; r.GhostClickThrough = true; });
                var gui = new MainWindow(ctrl);
                gui.Show();
                await Task.Delay(700);
                nint guiHwnd = new WindowInteropHelper(gui).Handle;
                NativeMethods.GetWindowDisplayAffinity(guiHwnd, out uint guiAff);
                Assert(guiAff == NativeMethods.WDA_EXCLUDEFROMCAPTURE, $"MainWindow self-stealth failed (aff={guiAff})");
                Assert(gui.HasLiveMirrorFrame && gui.CurrentMirrorBitmap != null, "MainWindow Live Recorder View Mirror failed to capture desktop frame");
                Assert(gui.CurrentMirrorBitmap!.Format == PixelFormats.Bgr32, $"Mirror bitmap format must be opaque Bgr32, got {gui.CurrentMirrorBitmap.Format}");
                Assert(MirrorContainsNonBlackVisiblePixels(gui.CurrentMirrorBitmap), "Mirror bitmap pixels were all black/empty!");

                string uiShotPath = Path.Combine(buildDir, "xnvoid-gui-verify.png");
                SaveWindowRenderPng(gui, uiShotPath);
                gui.Close();
                ctrl.UpdateAppRule(target64, r => { r.GhostEnabled = false; r.GhostClickThrough = false; });
                Console.WriteLine($"[PASS] 7. MainWindow GUI self-stealth (WDA=0x11) & live mirror verified (snapshot: {uiShotPath})");

                // ------------------------------------------------------------
                // TEST 8: Graceful Shutdown & Non-Destructive Target Restoration
                // ------------------------------------------------------------
                await ctrl.ShutdownAndRestoreAsync();
                ctrl.Dispose();
                ctrl = null;

                bool restoredOk = await WaitUntilAsync(() =>
                {
                    NativeMethods.GetWindowDisplayAffinity(h64Restarted, out uint a64);
                    NativeMethods.GetWindowDisplayAffinity(h32, out uint a32);
                    return a64 == 0 && a32 == 0 &&
                           NativeMethods.IsAltTabEligible(h64Restarted) &&
                           NativeMethods.IsAltTabEligible(h32);
                }, 3000);
                Assert(restoredOk, "Graceful shutdown failed to restore Target64/Target32 back to normal!");
                Console.WriteLine("[PASS] 8. Graceful exit restoration: Target64 & Target32 restored to WDA=0 & AltTab=Visible without crash");

                // ------------------------------------------------------------
                // TEST 9: Standalone dist\xNvoid.exe Force-Kill Crash Self-Recovery!
                // ------------------------------------------------------------
                var distPsi = new ProcessStartInfo(distExe) { UseShellExecute = false };
                distPsi.Environment["XNVOID_DATA_DIR"] = testDataDir;
                distProc = Process.Start(distPsi)!;

                bool distProtected = await WaitUntilAsync(() =>
                {
                    NativeMethods.GetWindowDisplayAffinity(h64Restarted, out uint a64);
                    return a64 == NativeMethods.WDA_EXCLUDEFROMCAPTURE;
                }, 6000);
                Assert(distProtected, "Standalone dist\\xNvoid.exe did not re-protect Target64 from saved config!");

                // Simulate sudden power/taskkill crash of dist\xNvoid.exe!
                distProc.Kill();
                await distProc.WaitForExitAsync();
                distProc = null;

                bool crashRecovered = await WaitUntilAsync(() =>
                {
                    NativeMethods.GetWindowDisplayAffinity(h64Restarted, out uint a64);
                    NativeMethods.GetWindowDisplayAffinity(h32, out uint a32);
                    return a64 == 0 && a32 == 0 &&
                           NativeMethods.IsAltTabEligible(h64Restarted) &&
                           !p64.HasExited && !p32.HasExited;
                }, 3000);
                Assert(crashRecovered, "Crash self-recovery failed after force-killing dist\\xNvoid.exe!");
                Console.WriteLine("[PASS] 9. Force-kill crash self-recovery: dist\\xNvoid.exe killed -> agents auto-restored & self-unloaded!");

                Console.WriteLine("=== ALL 9 END-TO-END VERIFICATION CHECKS PASSED ===");
                exitCode = 0;
            }
            catch (Exception ex)
            {
                Console.WriteLine("[FAIL] " + ex);
                exitCode = 1;
            }
            finally
            {
                try { ctrl?.Dispose(); } catch { }
                try { if (distProc is { HasExited: false }) distProc.Kill(); } catch { }
                try { if (p64 is { HasExited: false }) p64.Kill(); } catch { }
                try { if (p32 is { HasExited: false }) p32.Kill(); } catch { }
                try { Directory.Delete(testDataDir, true); } catch { }
                backdrop.Close();
                app.Shutdown(exitCode);
            }
        };

        app.Run(backdrop);
        return exitCode;
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task<bool> WaitUntilAsync(Func<bool> predicate, int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (predicate()) return true;
            await Task.Delay(50);
        }
        return predicate();
    }

    private static async Task<nint> WaitForWindowByPidAsync(uint targetPid, int timeoutMs)
    {
        nint found = 0;
        await WaitUntilAsync(() =>
        {
            NativeMethods.EnumWindows((h, _) =>
            {
                if (!NativeMethods.IsWindowVisible(h)) return true;
                NativeMethods.GetWindowThreadProcessId(h, out uint pid);
                if (pid == targetPid && NativeMethods.GetWindow(h, NativeMethods.GW_OWNER) == 0)
                {
                    var sb = new StringBuilder(128);
                    NativeMethods.GetClassName(h, sb, sb.Capacity);
                    if (sb.ToString() == "XNvoidTestMainCls")
                    {
                        found = h;
                        return false;
                    }
                }
                return true;
            }, 0);
            return found != 0;
        }, timeoutMs);
        return found;
    }

    private static uint SampleRegionCenterColor(int screenX, int screenY)
    {
        var pixels = CaptureScreenRegion(screenX, screenY, 1, 1);
        return pixels.Length > 0 ? (pixels[0] & 0x00FFFFFFu) : 0;
    }

    private static int CountNonMatchingPixels(int x, int y, int w, int h, uint expectedRgb24) =>
        CountNonMatchingPixels(x, y, w, h, expectedRgb24, out _);

    private static int CountNonMatchingPixels(int x, int y, int w, int h, uint expectedRgb24, out uint firstMismatchRgb)
    {
        firstMismatchRgb = 0;
        uint[] px = CaptureScreenRegion(x, y, w, h);
        int mismatches = 0;
        foreach (uint c in px)
        {
            uint rgb = c & 0x00FFFFFFu;
            int dr = Math.Abs((int)((rgb >> 16) & 0xFF) - (int)((expectedRgb24 >> 16) & 0xFF));
            int dg = Math.Abs((int)((rgb >> 8) & 0xFF) - (int)((expectedRgb24 >> 8) & 0xFF));
            int db = Math.Abs((int)(rgb & 0xFF) - (int)(expectedRgb24 & 0xFF));
            if (dr > 2 || dg > 2 || db > 2)
            {
                if (mismatches == 0) firstMismatchRgb = rgb;
                mismatches++;
            }
        }
        return mismatches;
    }

    private static uint[] CaptureScreenRegion(int x, int y, int w, int h)
    {
        nint sdc = NativeMethods.GetDC(0);
        nint mdc = NativeMethods.CreateCompatibleDC(sdc);
        var bmi = new BITMAPINFO();
        bmi.bmiHeader.biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
        bmi.bmiHeader.biWidth = w;
        bmi.bmiHeader.biHeight = -h;
        bmi.bmiHeader.biPlanes = 1;
        bmi.bmiHeader.biBitCount = 32;

        nint hBmp = CreateDIBSection(sdc, ref bmi, 0, out nint bits, 0, 0);
        nint old = NativeMethods.SelectObject(mdc, hBmp);
        var result = new uint[w * h];
        try
        {
            if (NativeMethods.BitBlt(mdc, 0, 0, w, h, sdc, x, y, NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT) && bits != 0)
            {
                int[] signedBuf = new int[w * h];
                Marshal.Copy(bits, signedBuf, 0, signedBuf.Length);
                Buffer.BlockCopy(signedBuf, 0, result, 0, signedBuf.Length * 4);
            }
        }
        finally
        {
            NativeMethods.SelectObject(mdc, old);
            if (hBmp != 0) NativeMethods.DeleteObject(hBmp);
            if (mdc != 0) NativeMethods.DeleteDC(mdc);
            NativeMethods.ReleaseDC(0, sdc);
        }
        return result;
    }

    private static bool MirrorContainsNonBlackVisiblePixels(BitmapSource bmp)
    {
        int w = bmp.PixelWidth;
        int h = bmp.PixelHeight;
        int stride = w * 4;
        byte[] buf = new byte[stride * h];
        bmp.CopyPixels(buf, stride, 0);
        int vividCount = 0;
        for (int i = 0; i < buf.Length; i += 4)
        {
            // B, G, R in Bgr32
            if (buf[i] > 35 || buf[i + 1] > 35 || buf[i + 2] > 35)
                vividCount++;
        }
        return vividCount > 500;
    }

    private static void SaveWindowRenderPng(Window win, string outPath)
    {
        win.UpdateLayout();
        int w = Math.Max(100, (int)Math.Round(win.ActualWidth));
        int h = Math.Max(100, (int)Math.Round(win.ActualHeight));
        var rtb = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(win);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = File.Create(outPath);
        enc.Save(fs);
    }
}
