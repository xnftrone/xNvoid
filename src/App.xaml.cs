using System.Threading;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using XNvoid.Core;

namespace XNvoid;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\xNvoid.SingleInstance.v2";
    private const string SummonEventName = @"Local\xNvoid.SummonConsole.v2";

    private Mutex? _instanceMutex;
    private EventWaitHandle? _summonEvent;
    private CancellationTokenSource? _summonCts;
    private StealthController? _controller;

    internal static StealthController? ActiveController { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
        // Support automated headless verification mode: xNvoid.exe --verify ...
        if (e.Args.Length > 0 && string.Equals(e.Args[0], "--self-test-target", StringComparison.OrdinalIgnoreCase))
        {
            base.OnStartup(e);
            RunSyntheticTargetWindow(e.Args);
            return;
        }

        _instanceMutex = new Mutex(true, SingleInstanceMutexName, out bool createdNew);
        if (!createdNew)
        {
            // Another instance is already running (even if completely stealthed from taskbar & tray!) -> signal it to summon!
            try
            {
                using var ev = EventWaitHandle.OpenExisting(SummonEventName);
                ev.Set();
            }
            catch { }
            Shutdown(0);
            return;
        }

        base.OnStartup(e);

        _controller = new StealthController();
        ActiveController = _controller;

        DispatcherUnhandledException += (_, exArgs) =>
        {
            exArgs.Handled = true;
        };

        var mainWin = new MainWindow(_controller);
        MainWindow = mainWin;
        mainWin.Show();

        // Listen for second-instance summon signals so double-clicking xNvoid.exe always brings up the stealth console
        _summonEvent = new EventWaitHandle(false, EventResetMode.AutoReset, SummonEventName);
        _summonCts = new CancellationTokenSource();
        var token = _summonCts.Token;
        _ = Task.Run(() =>
        {
            while (!token.IsCancellationRequested)
            {
                int idx = WaitHandle.WaitAny([_summonEvent, token.WaitHandle]);
                if (idx == 0)
                {
                    Dispatcher.BeginInvoke(() => mainWin.SummonSelf());
                }
                else break;
            }
        }, token);
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _summonCts?.Cancel(); } catch { }
        try { _summonEvent?.Dispose(); } catch { }
        try
        {
            if (_controller != null)
            {
                var snap = _controller.GetSettingsSnapshot();
                if (snap.RestoreAllOnExit)
                {
                    _controller.ShutdownAndRestoreAsync().GetAwaiter().GetResult();
                }
                else
                {
                    _controller.Dispose();
                }
            }
        }
        catch { }

        try
        {
            _instanceMutex?.ReleaseMutex();
            _instanceMutex?.Dispose();
        }
        catch { }
        base.OnExit(e);
    }

    /// <summary>
    /// Built-in synthetic target app mode used by automated end-to-end verification tests
    /// (creates a bright red window + popup window to test real cross-process injection, zero-shadow capture, & crash recovery).
    /// </summary>
    private void RunSyntheticTargetWindow(string[] args)
    {
        string title = args.Length > 1 ? args[1] : "xNvoidSyntheticTarget";
        var win = new Window
        {
            Title = title,
            Width = 280,
            Height = 190,
            Left = 220,
            Top = 200,
            Topmost = true,
            ShowInTaskbar = true,
            WindowStyle = WindowStyle.SingleBorderWindow,
            Background = System.Windows.Media.Brushes.Crimson
        };

        // If args contains --spawn-popup, automatically open a bright lime owned popup after 900ms to test 0-frame popup hiding!
        if (args.Any(a => a == "--spawn-popup"))
        {
            win.Loaded += async (_, _) =>
            {
                await Task.Delay(900);
                var pop = new Window
                {
                    Title = title + "_Popup",
                    Owner = win,
                    Width = 160,
                    Height = 110,
                    Left = 270,
                    Top = 240,
                    Topmost = true,
                    ShowInTaskbar = false,
                    WindowStyle = WindowStyle.None,
                    Background = System.Windows.Media.Brushes.Lime
                };
                pop.Show();
            };
        }
        win.Show();
    }
}
