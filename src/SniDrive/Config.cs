namespace SniDrive;

/// <summary>
/// Runtime configuration, populated from command-line arguments with sensible defaults.
/// </summary>
public sealed class Config
{
    /// <summary>SNI gRPC endpoint. SNI listens on 8191 by default.</summary>
    public string Endpoint { get; set; } = "http://localhost:8191";

    /// <summary>Drive letter to mount on (single letter, no colon).</summary>
    public char DriveLetter { get; set; } = 'S';

    /// <summary>Volume label shown in Explorer.</summary>
    public string VolumeLabel { get; set; } = "FXPAK";

    /// <summary>How often to poll SNI for device presence, in milliseconds.</summary>
    public int PollIntervalMs { get; set; } = 2000;

    /// <summary>
    /// Number of consecutive missed polls before we consider the device gone and
    /// unmount. Debounces brief USB hiccups.
    /// </summary>
    public int DetachDebounceCount { get; set; } = 3;

    /// <summary>Directory-listing cache TTL in milliseconds.</summary>
    public int DirCacheTtlMs { get; set; } = 1000;

    /// <summary>
    /// Whole-file content cache TTL in milliseconds. Explorer opens a file
    /// several times per copy; this caches the bytes so the card is read at
    /// most once within the window. Kept short so external changes to the card
    /// are picked up reasonably soon.
    /// </summary>
    public int ContentCacheTtlMs { get; set; } = 30_000;

    /// <summary>Total memory budget for the content cache, in bytes.</summary>
    public long ContentCacheBudgetBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Run with a system-tray icon (default). When launched with no arguments
    /// (double-click), this is the mode: background, tray icon, no console.
    /// </summary>
    public bool Tray { get; set; } = true;

    /// <summary>
    /// Run in the foreground attached to the console instead of the tray. Set by
    /// --console; useful when launching from a terminal and watching output.
    /// </summary>
    public bool ConsoleMode { get; set; }

    /// <summary>Run the gRPC self-test (list devices) and exit.</summary>
    public bool SelfTest { get; set; }

    /// <summary>Verbose logging of every filesystem callback.</summary>
    public bool Verbose { get; set; }

    /// <summary>The mount point WinFsp expects, e.g. "S:".</summary>
    public string MountPoint => $"{char.ToUpperInvariant(DriveLetter)}:";

    public static Config Parse(string[] args)
    {
        var c = new Config();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            string? Next() => i + 1 < args.Length ? args[++i] : null;

            switch (a)
            {
                case "--endpoint":
                    c.Endpoint = NormalizeEndpoint(Next() ?? c.Endpoint);
                    break;
                case "--drive":
                    var d = Next();
                    if (!string.IsNullOrEmpty(d)) c.DriveLetter = char.ToUpperInvariant(d![0]);
                    break;
                case "--label":
                    c.VolumeLabel = Next() ?? c.VolumeLabel;
                    break;
                case "--poll":
                    if (int.TryParse(Next(), out var p)) c.PollIntervalMs = p;
                    break;
                case "--tray":
                    c.Tray = true;
                    c.ConsoleMode = false;
                    break;
                case "--console":
                    c.ConsoleMode = true;
                    c.Tray = false;
                    break;
                case "--selftest":
                    c.SelfTest = true;
                    break;
                case "--verbose":
                case "-v":
                    c.Verbose = true;
                    break;
                case "--help":
                case "-h":
                case "/?":
                    throw new HelpRequested();
                default:
                    throw new ArgumentException($"Unknown argument: {a}");
            }
        }
        return c;
    }

    /// <summary>Accept "host:port" as well as a full URL; gRPC needs a scheme.</summary>
    private static string NormalizeEndpoint(string ep)
    {
        if (ep.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            ep.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            return ep;
        return "http://" + ep;
    }

    public const string Usage = """
        sni-drive — mount an sd2snes/FXPak SD card as a Windows drive via SNI.

        Usage:
          sni-drive [options]

        By default (e.g. when double-clicked) sni-drive runs in the background with
        a system-tray icon and no console. The tray menu can show a console and
        toggle verbose logging.

        Options:
          --drive <letter>     Drive letter to mount (default: S)
          --endpoint <addr>    SNI gRPC endpoint (default: http://localhost:8191)
          --label <name>       Volume label (default: FXPAK)
          --poll <ms>          Device poll interval in ms (default: 2000)
          --tray               Run in the background with a tray icon (default)
          --console            Run in the foreground attached to the console
          --selftest           List SNI devices and exit (no mount)
          --verbose, -v        Verbose filesystem logging
          --help, -h           Show this help

        Requires: the WinFsp runtime (winfsp.org) installed, and SNI running with
        an sd2snes/FXPak connected.
        """;
}

public sealed class HelpRequested : Exception { }
