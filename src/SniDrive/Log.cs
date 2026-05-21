namespace SniDrive;

/// <summary>Minimal timestamped console logger.</summary>
public static class Log
{
    public static bool Verbose;

    public static void Info(string msg) => Write("INFO", msg);
    public static void Warn(string msg) => Write("WARN", msg);
    public static void Error(string msg) => Write("ERR ", msg);

    public static void Debug(string msg)
    {
        if (Verbose) Write("DBG ", msg);
    }

    private static void Write(string level, string msg)
        => Console.WriteLine($"{DateTime.Now:HH:mm:ss} [{level}] {msg}");
}
