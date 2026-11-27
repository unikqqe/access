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

    protected override void OnStartup(StartupEventArgs e)
    {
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

    /// <summary>Asks Windows 10 (20H1+) / 11 to draw the title bar dark (black on Windows 11) to match the window.</summary>
    public static void UseDarkTitleBar(Window w)
    {
        try
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            int on = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)   // DWMWA_USE_IMMERSIVE_DARK_MODE
                DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));        // pre-20H1 value
            int black = 0x000000;                                            // COLORREF, matches the window
            DwmSetWindowAttribute(hwnd, 35, ref black, sizeof(int));         // DWMWA_CAPTION_COLOR (Windows 11)
        }
        catch { /* cosmetic only */ }
    }

    [DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
}
