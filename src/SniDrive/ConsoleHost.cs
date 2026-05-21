using System.Runtime.InteropServices;

namespace SniDrive;

/// <summary>
/// Manages a console window for a GUI-subsystem (WinExe) process. The app has no
/// console by default (clean double-click launch); this can attach to a parent
/// terminal for command-line use, or allocate an on-demand console that the tray
/// menu shows and hides.
/// </summary>
public static class ConsoleHost
{
    private const int ATTACH_PARENT_PROCESS = -1;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AllocConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetConsoleWindow();

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    private static bool _allocated;

    /// <summary>True if a console is currently allocated and visible.</summary>
    public static bool Visible { get; private set; }

    /// <summary>
    /// If launched from an existing terminal, attach to it so stdout goes to that
    /// terminal (normal command-line behaviour for a WinExe). Returns true if a
    /// parent console was attached.
    /// </summary>
    public static bool AttachToParent()
    {
        if (AttachConsole(ATTACH_PARENT_PROCESS))
        {
            RedirectStdOut();
            Visible = true;
            return true;
        }
        return false;
    }

    /// <summary>Allocate (first time) or re-show an on-demand console window.</summary>
    public static void Show()
    {
        if (!_allocated)
        {
            if (!AllocConsole()) return;
            _allocated = true;
            RedirectStdOut();
            Console.Title = "sni-drive";
        }
        var hwnd = GetConsoleWindow();
        if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_SHOW);
        Visible = true;
    }

    /// <summary>Hide the on-demand console window (keeps it allocated).</summary>
    public static void Hide()
    {
        var hwnd = GetConsoleWindow();
        if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_HIDE);
        Visible = false;
    }

    public static void Toggle()
    {
        if (Visible) Hide();
        else Show();
    }

    /// <summary>
    /// Rebind Console.Out to the newly attached/allocated conhost. After
    /// Alloc/AttachConsole the CLR's cached stdout handle is stale, so writes
    /// would otherwise go nowhere.
    /// </summary>
    private static void RedirectStdOut()
    {
        try
        {
            var stdout = new StreamWriter(Console.OpenStandardOutput()) { AutoFlush = true };
            Console.SetOut(stdout);
        }
        catch { /* best effort */ }
    }
}
