using System.Runtime.InteropServices;
using Microsoft.Win32;
using Fsp;
using SniDrive;
using SniDrive.Fs;
using SniDrive.Sni;

// This is a GUI-subsystem (WinExe) app, so it has no console by default. If it
// was started from a terminal, attach to that terminal so command-line output
// (help, selftest, errors, --console) shows up there as a user expects.
bool hasParentConsole = ConsoleHost.AttachToParent();

Config config;
try
{
    config = Config.Parse(args);
}
catch (HelpRequested)
{
    Console.WriteLine(Config.Usage);
    return 0;
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    Console.Error.WriteLine();
    Console.Error.WriteLine(Config.Usage);
    return 2;
}

// If foreground console mode was requested but we weren't launched from a
// terminal, allocate our own console window to run in.
if (config.ConsoleMode && !hasParentConsole)
    ConsoleHost.Show();

Log.Verbose = config.Verbose;

using var client = new SniClient(config.Endpoint);

if (config.SelfTest)
    return await SelfTest(client, config);

// Locate and pre-load the native WinFsp runtime before any Fsp type is used.
try
{
    if (!EnsureWinFspLoaded())
    {
        Log.Error("WinFsp runtime not found. Install it from https://winfsp.org/ and retry.");
        return 3;
    }
}
catch (Exception ex)
{
    Log.Error($"failed to load the WinFsp runtime: {ex.Message}");
    return 3;
}

var app = new MountManager(client, config);
app.Start();

Log.Info($"sni-drive watching {config.Endpoint}; will mount on {config.MountPoint} when a device appears.");

if (config.Tray)
{
    // Background tray mode (the double-click default): the tray menu owns the
    // lifecycle and can summon a console / toggle verbose logging.
    TrayHost.Run(app, config);
}
else
{
    Log.Info("running in console mode; Ctrl+C to quit.");
    await WaitForCtrlC();
}

app.Dispose();
return 0;

// --- helpers ----------------------------------------------------------------

static async Task<int> SelfTest(SniClient client, Config config)
{
    Log.Info($"querying {config.Endpoint} for devices...");

    IReadOnlyList<SNI.DevicesResponse.Types.Device> all;
    try
    {
        all = await client.ListAllDevicesAsync();
    }
    catch (Exception ex)
    {
        Log.Error($"ListDevices RPC failed: {ex.Message}");
        return 1;
    }

    if (all.Count == 0)
    {
        Log.Warn("SNI returned zero devices (is the FXPak connected and recognized by SNI?)");
        return 1;
    }

    foreach (var d in all)
    {
        var caps = string.Join(", ", d.Capabilities);
        Log.Info($"  {d.DisplayName}  kind={d.Kind}  uri={d.Uri}");
        Log.Info($"      capabilities: [{caps}]");
        bool usable = d.Capabilities.Contains(SNI.DeviceCapability.ReadDirectory)
            && d.Capabilities.Contains(SNI.DeviceCapability.GetFile)
            && d.Capabilities.Contains(SNI.DeviceCapability.PutFile);
        Log.Info($"      usable as drive: {usable}");
    }
    return 0;
}

// Ensure the native WinFsp DLL is loaded into the process before any Fsp type
// is touched. WinFsp.Net's own loader tries LoadLibrary("winfsp-x64.dll") and
// then falls back to reading the registry InstallDir — but the InstallDir key
// commonly exists only in the 32-bit (WOW6432Node) view, which a 64-bit process
// does not see, so that fallback throws "path is empty". It also fails under
// single-file publish where the standard search path doesn't reach WinFsp's
// bin. Pre-loading by full path sidesteps both: once the module is in the
// process, WinFsp.Net's LoadLibrary("winfsp-x64.dll") resolves to it.
static bool EnsureWinFspLoaded()
{
    string? binDir = FindWinFspBinDir();
    if (binDir is null)
    {
        Log.Debug("WinFsp bin dir not found");
        return false;
    }
    Log.Debug($"WinFsp bin dir: {binDir}");

    // Add WinFsp's bin to the native DLL search path so WinFsp.Net's own
    // LoadLibrary("winfsp-x64.dll") (bare name) resolves before it falls back to
    // its registry branch (which fails on x64 because InstallDir is only in the
    // 32-bit registry view).
    SetDllDirectory(binDir);

    string dll = Path.Combine(binDir, Environment.Is64BitProcess ? "winfsp-x64.dll" : "winfsp-x86.dll");
    if (!File.Exists(dll))
    {
        Log.Debug($"native DLL missing: {dll}");
        return false;
    }

    IntPtr h = NativeLibrary.Load(dll);
    Log.Debug($"pre-loaded {dll} -> 0x{h:X}");
    return h != IntPtr.Zero;
}

[DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
static extern bool SetDllDirectory(string lpPathName);

static string? FindWinFspBinDir()
{
    // 1) Explicit override.
    var env = Environment.GetEnvironmentVariable("WINFSP_INSTALL");
    if (!string.IsNullOrEmpty(env))
    {
        var bin = Path.Combine(env, "bin");
        if (Directory.Exists(bin)) return bin;
    }

    // 2) Registry InstallDir — check both views; WinFsp commonly registers only
    //    under WOW6432Node even on x64.
    foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
    {
        try
        {
            using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var key = hklm.OpenSubKey(@"SOFTWARE\WinFsp");
            if (key?.GetValue("InstallDir") is string dir)
            {
                var bin = Path.Combine(dir, "bin");
                if (Directory.Exists(bin)) return bin;
            }
        }
        catch { /* try next view */ }
    }

    // 3) Standard install locations.
    foreach (var pf in new[]
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
    })
    {
        if (string.IsNullOrEmpty(pf)) continue;
        var bin = Path.Combine(pf, "WinFsp", "bin");
        if (Directory.Exists(bin)) return bin;
    }

    return null;
}

static Task WaitForCtrlC()
{
    var tcs = new TaskCompletionSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; tcs.TrySetResult(); };
    return tcs.Task;
}
