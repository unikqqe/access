using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace Access.Views;

/// <summary>
/// The notification-area (tray) icon that keeps Access reachable while its window is hidden.
/// Click it to open the window; right-click for Open Access / Quit.
/// Plain Shell_NotifyIcon on a hidden window of its own, so the app doesn't need WinForms.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    const int CallbackMessage = 0x8001;   // WM_APP + 1
    const int CmdOpen = 1, CmdQuit = 2;

    readonly HwndSource _window;
    readonly IntPtr _hwnd;
    readonly int _taskbarCreated;
    readonly IntPtr _icon;
    readonly bool _ownsIcon;
    string _tip;
    bool _disposed;

    /// <summary>Raised when the user clicks the icon or picks Open Access.</summary>
    public event Action? Open;
    /// <summary>Raised when the user picks Quit.</summary>
    public event Action? Quit;

    /// <summary>True while the icon is in the notification area, so hiding the window leaves a way back.</summary>
    public bool IsShown { get; private set; }

    public TrayIcon(string tip)
    {
        _tip = Clip(tip);
        // A hidden top-level window, not a message-only one: those never get the TaskbarCreated broadcast.
        _window = new HwndSource(new HwndSourceParameters("Access tray") { WindowStyle = 0, ExtendedWindowStyle = WS_EX_TOOLWINDOW });
        _window.AddHook(WndProc);
        _hwnd = _window.Handle;

        // Access runs elevated, and UIPI drops messages from Explorer unless they are allowed. TaskbarCreated
        // is broadcast when Explorer restarts, which also empties the notification area.
        _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
        ChangeWindowMessageFilterEx(_hwnd, _taskbarCreated, MSGFLT_ALLOW, IntPtr.Zero);
        ChangeWindowMessageFilterEx(_hwnd, CallbackMessage, MSGFLT_ALLOW, IntPtr.Zero);

        // The exe's own icon (Assets\access.ico) at small-icon size.
        if (Environment.ProcessPath is { } exe && ExtractIconEx(exe, 0, IntPtr.Zero, out var small, 1) > 0 && small != IntPtr.Zero)
        {
            _icon = small;
            _ownsIcon = true;
        }
        else _icon = LoadIcon(IntPtr.Zero, IDI_APPLICATION);

        // Don't leave a dead icon behind if the process ends without Dispose (crash, Environment.Exit).
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Remove();
        AppDomain.CurrentDomain.UnhandledException += (_, _) => Remove();

        Add();
    }

    public void SetToolTip(string tip)
    {
        _tip = Clip(tip);
        if (!IsShown) return;
        var d = Data(NIF_TIP | NIF_SHOWTIP);
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    void Add()
    {
        var d = Data(NIF_MESSAGE | NIF_ICON | NIF_TIP | NIF_SHOWTIP);
        IsShown = Shell_NotifyIcon(NIM_ADD, ref d);
        if (!IsShown) return;
        // Version 4: clicks arrive as NIN_SELECT / NIN_KEYSELECT and right-click as WM_CONTEXTMENU,
        // with the icon's position, so the icon works from the keyboard (Win+B) too.
        d.uVersion = NOTIFYICON_VERSION_4;
        Shell_NotifyIcon(NIM_SETVERSION, ref d);
    }

    /// <summary>Takes the icon out of the notification area. Safe from any thread and more than once.</summary>
    void Remove()
    {
        var d = Data(0);
        Shell_NotifyIcon(NIM_DELETE, ref d);
        IsShown = false;
    }

    IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == _taskbarCreated) { Add(); return IntPtr.Zero; }   // Explorer restarted: put the icon back
        if (msg != CallbackMessage) return IntPtr.Zero;
        handled = true;
        switch ((int)((long)lParam & 0xFFFF))
        {
            case NIN_SELECT:
            case NIN_KEYSELECT:
                Raise(Open);
                break;
            case WM_CONTEXTMENU:
                long anchor = (long)wParam;   // where the icon is, in screen pixels
                ShowMenu((short)(anchor & 0xFFFF), (short)((anchor >> 16) & 0xFFFF));
                break;
        }
        return IntPtr.Zero;
    }

    void ShowMenu(int x, int y)
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        int cmd;
        try
        {
            AppendMenu(menu, MF_STRING, CmdOpen, "&Open Access");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, CmdQuit, "&Quit");
            SetMenuDefaultItem(menu, CmdOpen, 0);
            // Without the foreground call the menu doesn't close when the user clicks elsewhere, and
            // without the WM_NULL it can fail to open the next time (KB135788).
            SetForegroundWindow(_hwnd);
            cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD | TPM_NONOTIFY, x, y, _hwnd, IntPtr.Zero);
            PostMessage(_hwnd, WM_NULL, IntPtr.Zero, IntPtr.Zero);
        }
        finally { DestroyMenu(menu); }
        if (cmd == CmdOpen) Raise(Open);
        else if (cmd == CmdQuit) Raise(Quit);
    }

    // Run the handler after this window message returns, so a dialog it shows isn't nested inside it.
    void Raise(Action? handler)
    {
        if (handler != null) _window.Dispatcher.InvokeAsync(handler);
    }

    NOTIFYICONDATA Data(int flags) => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = CallbackMessage,
        hIcon = _icon,
        szTip = _tip,
        szInfo = "",
        szInfoTitle = "",
    };

    static string Clip(string s) => s.Length <= 127 ? s : s[..127];

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Remove();
        _window.RemoveHook(WndProc);
        _window.Dispose();
        if (_ownsIcon) DestroyIcon(_icon);
    }

    // ---------- Win32 ----------

    const int NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2, NIM_SETVERSION = 4;
    const int NIF_MESSAGE = 0x1, NIF_ICON = 0x2, NIF_TIP = 0x4, NIF_SHOWTIP = 0x80;
    const int NOTIFYICON_VERSION_4 = 4;
    const int NIN_SELECT = 0x400, NIN_KEYSELECT = 0x401;
    const int WM_NULL = 0x0, WM_CONTEXTMENU = 0x7B;
    const int WS_EX_TOOLWINDOW = 0x80;
    const int MSGFLT_ALLOW = 1;
    const int MF_STRING = 0x0, MF_SEPARATOR = 0x800;
    const int TPM_RIGHTBUTTON = 0x2, TPM_NONOTIFY = 0x80, TPM_RETURNCMD = 0x100;
    static readonly IntPtr IDI_APPLICATION = new(32512);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;   // union with uTimeout
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern bool Shell_NotifyIcon(int message, ref NOTIFYICONDATA data);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern uint ExtractIconEx(string file, int index, IntPtr largeIcons, out IntPtr smallIcon, uint count);

    [DllImport("user32.dll")]
    static extern IntPtr LoadIcon(IntPtr instance, IntPtr name);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern int RegisterWindowMessage(string name);

    [DllImport("user32.dll")]
    static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, int message, int action, IntPtr changeFilterStruct);

    [DllImport("user32.dll")]
    static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern bool AppendMenu(IntPtr menu, int flags, int id, string? text);

    [DllImport("user32.dll")]
    static extern bool SetMenuDefaultItem(IntPtr menu, int item, int byPosition);

    [DllImport("user32.dll")]
    static extern int TrackPopupMenuEx(IntPtr menu, int flags, int x, int y, IntPtr hwnd, IntPtr tpmParams);

    [DllImport("user32.dll")]
    static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    static extern bool SetForegroundWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
}
