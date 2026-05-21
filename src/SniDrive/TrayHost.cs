using System.Runtime.InteropServices;

namespace SniDrive;

/// <summary>
/// System-tray UI implemented directly on the Win32 shell API (no WinForms /
/// System.Drawing dependency). Creates a hidden message-only window to receive
/// the notify-icon callbacks, shows a right-click popup menu, and runs the
/// message loop on the calling (main) thread.
/// </summary>
public static class TrayHost
{
    // --- Win32 interop ------------------------------------------------------

    private const int WM_APP = 0x8000;
    private const int WM_TRAYICON = WM_APP + 1;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_COMMAND = 0x0111;
    private const int WM_DESTROY = 0x0002;

    private const int NIM_ADD = 0x0000;
    private const int NIM_MODIFY = 0x0001;
    private const int NIM_DELETE = 0x0002;
    private const int NIF_MESSAGE = 0x0001;
    private const int NIF_ICON = 0x0002;
    private const int NIF_TIP = 0x0004;

    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint MF_STRING = 0x0000;
    private const uint MF_SEPARATOR = 0x0800;
    private const uint MF_GRAYED = 0x0001;
    private const uint MF_CHECKED = 0x0008;

    private const int CMD_EXIT = 1;
    private const int CMD_TOGGLE_CONSOLE = 2;
    private const int CMD_TOGGLE_VERBOSE = 3;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public POINT pt;
    }

    private delegate IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASS
    {
        public uint style;
        public WndProc lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WNDCLASS lpWndClass);

    [DllImport("user32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(
        int dwExStyle, string lpClassName, string lpWindowName, int dwStyle,
        int x, int y, int nWidth, int nHeight,
        IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int GetMessageW(out MSG lpMsg, IntPtr hWnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern IntPtr DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll")]
    private static extern void PostQuitMessage(int nExitCode);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern uint GetModuleFileNameW(IntPtr hModule, char[] lpFilename, uint nSize);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, uint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool TrackPopupMenu(
        IntPtr hMenu, uint uFlags, int x, int y, int nReserved, IntPtr hWnd, IntPtr prcRect);

    // IDI_APPLICATION = 32512, passed as an integer "resource" pointer.
    private static readonly IntPtr IDI_APPLICATION = new(32512);

    // --- state --------------------------------------------------------------

    // Keep references alive for the lifetime of the loop so the GC doesn't
    // collect the delegate (it's called from native code) or our data.
    private static WndProc? _wndProcDelegate;
    private static NOTIFYICONDATA _nid;
    private static MountManager? _app;
    private static Config? _config;

    public static void Run(MountManager app, Config config)
    {
        _app = app;
        _config = config;

        IntPtr hInstance = GetModuleHandle(null);
        const string className = "SniDriveTrayWindow";

        _wndProcDelegate = WindowProc;
        var wc = new WNDCLASS
        {
            lpfnWndProc = _wndProcDelegate,
            hInstance = hInstance,
            lpszClassName = className,
        };
        RegisterClassW(ref wc);

        // Message-only window (HWND_MESSAGE parent = -3): never shown, just
        // receives the tray icon's callback messages.
        IntPtr hwnd = CreateWindowExW(
            0, className, "sni-drive", 0, 0, 0, 0, 0,
            new IntPtr(-3), IntPtr.Zero, hInstance, IntPtr.Zero);

        IntPtr hIcon = LoadTrayIcon(hInstance);

        _nid = new NOTIFYICONDATA
        {
            cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = hIcon,
            szTip = $"sni-drive — waiting for device ({config.MountPoint})",
        };
        Shell_NotifyIconW(NIM_ADD, ref _nid);

        // Reflect mount state into the tooltip.
        app.MountStateChanged += UpdateTooltip;
        UpdateTooltip(app.IsMounted);

        // Standard Win32 message loop.
        while (GetMessageW(out var msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }

        Shell_NotifyIconW(NIM_DELETE, ref _nid);
        DestroyWindow(hwnd);
    }

    private static IntPtr LoadTrayIcon(IntPtr hInstance)
    {
        // The icon is baked into the exe via <ApplicationIcon>, so extract the
        // exe's own first icon. This works under single-file publish (no loose
        // .ico file needed). Falls back to a stock system icon.
        try
        {
            var buf = new char[260];
            uint n = GetModuleFileNameW(IntPtr.Zero, buf, (uint)buf.Length);
            if (n > 0)
            {
                string exePath = new string(buf, 0, (int)n);
                IntPtr h = ExtractIconW(hInstance, exePath, 0);
                if (h != IntPtr.Zero && h != new IntPtr(1)) return h;
            }
        }
        catch { /* fall through to stock icon */ }
        return LoadIconW(IntPtr.Zero, IDI_APPLICATION);
    }

    private static void UpdateTooltip(bool mounted)
    {
        if (_config is null) return;
        _nid.szTip = mounted
            ? $"sni-drive — mounted {_config.MountPoint}"
            : $"sni-drive — waiting for device ({_config.MountPoint})";
        _nid.uFlags = NIF_TIP;
        Shell_NotifyIconW(NIM_MODIFY, ref _nid);
    }

    private static IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_TRAYICON:
                int evt = (int)(lParam.ToInt64() & 0xFFFF);
                if (evt is WM_RBUTTONUP or WM_LBUTTONUP)
                    ShowMenu(hWnd);
                return IntPtr.Zero;

            case WM_COMMAND:
                switch ((int)(wParam.ToInt64() & 0xFFFF))
                {
                    case CMD_EXIT:
                        PostQuitMessage(0);
                        break;
                    case CMD_TOGGLE_CONSOLE:
                        ConsoleHost.Toggle();
                        break;
                    case CMD_TOGGLE_VERBOSE:
                        Log.Verbose = !Log.Verbose;
                        Log.Info($"verbose logging {(Log.Verbose ? "enabled" : "disabled")}");
                        break;
                }
                return IntPtr.Zero;

            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
        }
        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private static void ShowMenu(IntPtr hWnd)
    {
        IntPtr menu = CreatePopupMenu();
        bool mounted = _app?.IsMounted ?? false;
        string status = mounted
            ? $"Mounted at {_config!.MountPoint}\\"
            : "Not mounted";
        AppendMenuW(menu, MF_STRING | MF_GRAYED, 0, status);
        AppendMenuW(menu, MF_SEPARATOR, 0, null);

        AppendMenuW(menu, MF_STRING, CMD_TOGGLE_CONSOLE,
            ConsoleHost.Visible ? "Hide console" : "Show console");
        AppendMenuW(menu, MF_STRING | (Log.Verbose ? MF_CHECKED : 0), CMD_TOGGLE_VERBOSE,
            "Verbose logging");
        AppendMenuW(menu, MF_SEPARATOR, 0, null);
        AppendMenuW(menu, MF_STRING, CMD_EXIT, "Exit");

        GetCursorPos(out var pt);
        // Required so the menu dismisses correctly when focus is lost.
        SetForegroundWindow(hWnd);
        TrackPopupMenu(menu, TPM_RIGHTBUTTON, pt.X, pt.Y, 0, hWnd, IntPtr.Zero);
        DestroyMenu(menu);
    }
}
