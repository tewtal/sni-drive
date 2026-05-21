using Fsp;
using SNI;
using SniDrive.Fs;
using SniDrive.Sni;

namespace SniDrive;

/// <summary>
/// Owns the device watcher and the WinFsp host. Mounts the drive when a usable
/// device attaches and unmounts when it detaches.
/// </summary>
public sealed class MountManager : IDisposable
{
    private readonly SniClient _client;
    private readonly Config _config;
    private readonly DeviceWatcher _watcher;
    private readonly object _lock = new();

    private FileSystemHost? _host;
    private string? _mountedUri;

    /// <summary>Raised after a successful mount / after unmount, for the tray UI.</summary>
    public event Action<bool>? MountStateChanged;

    public bool IsMounted { get { lock (_lock) return _host is not null; } }
    public string? MountedDeviceUri { get { lock (_lock) return _mountedUri; } }

    public MountManager(SniClient client, Config config)
    {
        _client = client;
        _config = config;
        _watcher = new DeviceWatcher(client, config);
        _watcher.Attached += OnAttached;
        _watcher.Detached += OnDetached;
    }

    public void Start() => _watcher.Start();

    private void OnAttached(DevicesResponse.Types.Device device)
    {
        lock (_lock)
        {
            if (_host is not null) return; // already mounted

            var fs = new SnesFileSystem(_client, device.Uri, _config);
            var host = new FileSystemHost(fs);
            int status = host.Mount(_config.MountPoint, null, false, 0);
            if (status != FileSystemBase.STATUS_SUCCESS)
            {
                Log.Error($"failed to mount {_config.MountPoint}: status 0x{status:X8} " +
                          "(is the drive letter free? is WinFsp installed?)");
                return;
            }
            _host = host;
            _mountedUri = device.Uri;
            Log.Info($"mounted {device.DisplayName} at {_config.MountPoint}\\");
        }
        MountStateChanged?.Invoke(true);
    }

    private void OnDetached(string uri)
    {
        bool changed = false;
        lock (_lock)
        {
            if (_host is null || _mountedUri != uri) return;
            _host.Unmount();
            _host = null;
            _mountedUri = null;
            changed = true;
            Log.Info($"unmounted {_config.MountPoint} (device gone)");
        }
        if (changed) MountStateChanged?.Invoke(false);
    }

    public void Dispose()
    {
        _watcher.Dispose();
        lock (_lock)
        {
            _host?.Unmount();
            _host = null;
        }
    }
}
