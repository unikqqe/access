using System.Reflection;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Access.Diagnostics;

namespace Access;

public partial class App : Application
{
    public static string Version { get; } =
        Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion.Split('+')[0]
        ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "?";

    // One Access per Windows session. It keeps running from its tray icon after the window is closed, so a
    // second launch must not start another UI that would fight the first over the tunnel: it asks the
    // running one to show its window and exits. Static fields so the handles live as long as the process.
    const string InstanceName = @"Local\Access-7d3f9b2e-4c61-4f0a-9a8e-2b5c1e6d8f40";
    static Mutex? _instance;
    static EventWaitHandle? _showRequest;

    /// <summary>True once Windows has asked the app to end (sign-out, restart, shutdown).</summary>
    public static bool IsSessionEnding { get; private set; }

    protected override void OnStartup(StartupEventArgs e)
    {
#if DEBUG
        // Dev aid: render every flag to one PNG and exit (see Views/FlagSheet.cs).
        if (e.Args is ["--flag-sheet", var sheetPath])
        {
            Views.FlagSheet.Write(sheetPath);
            Shutdown();
            return;
        }
        // Dev aid: screenshot the window's states with sample data, beside a running Access (Views/UiPreview.cs).
        if (e.Args is ["--ui-preview", var previewFolder])
        {
            Views.UiPreview.Run(previewFolder);
            Shutdown();
            return;
        }
#endif
        _instance = new Mutex(true, InstanceName, out bool first);
        _showRequest = new EventWaitHandle(false, EventResetMode.AutoReset, InstanceName + "-show");
        if (!first)
        {
            AllowSetForegroundWindow(ASFW_ANY);   // let the running Access bring its window to the front
            _showRequest.Set();
            Shutdown();
            return;
        }

        // Commands run as async void, so an exception there would otherwise vanish or kill the app
        // without a trace. Record every one in access.log. The tunnel runs in its own process, so it
        // (and the kill switch) is unaffected by a UI crash.
        DispatcherUnhandledException += OnDispatcherException;
        AppDomain.CurrentDomain.UnhandledException += (_, a) =>
            AppLog.Write("FATAL: unhandled exception: " + a.ExceptionObject);
        TaskScheduler.UnobservedTaskException += (_, a) =>
        {
            AppLog.Write("Background task failed: " + a.Exception.GetBaseException());
            a.SetObserved();
        };
        base.OnStartup(e);

        var window = new MainWindow();
        MainWindow = window;
        window.Show();

        var showRequest = _showRequest;
        new Thread(() =>
        {
            while (showRequest.WaitOne())
                Dispatcher.InvokeAsync(window.ShowFromTray);
        }) { IsBackground = true, Name = "Access show requests" }.Start();
    }

    protected override void OnSessionEnding(SessionEndingCancelEventArgs e)
    {
        IsSessionEnding = true;   // closing the window now exits instead of hiding to the tray
        base.OnSessionEnding(e);
    }

    void OnDispatcherException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        AppLog.Write("ERROR: unhandled exception: " + e.Exception);
        e.Handled = true;
        MessageBox.Show(
            $"Something went wrong:\n\n{e.Exception.GetBaseException().Message}\n\n" +
            $"Details were saved to {AppLog.FilePath}. Open Troubleshoot → Copy diagnostics to share them.",
            "Access", MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    /// <summary>Asks Windows 10 (20H1+) / 11 to draw the title bar dark (the page colour on Windows 11) to match the window.</summary>
    public static void UseDarkTitleBar(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            int on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)   // DWMWA_USE_IMMERSIVE_DARK_MODE
                DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));        // pre-20H1 value
            int page = 0x141414;                                             // COLORREF of Bg (#141414)
            DwmSetWindowAttribute(hwnd, 35, ref page, sizeof(int));          // DWMWA_CAPTION_COLOR (Windows 11)
        }
        catch { /* cosmetic only */ }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    const int ASFW_ANY = -1;

    [DllImport("user32.dll")]
    static extern bool AllowSetForegroundWindow(int processId);
}
