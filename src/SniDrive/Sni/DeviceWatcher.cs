using SNI;

namespace SniDrive.Sni;

/// <summary>
/// Polls SNI on a timer and raises <see cref="Attached"/> when a usable
/// filesystem device appears and <see cref="Detached"/> when it goes away.
/// Detach is debounced so a brief USB hiccup does not thrash the mount.
/// </summary>
public sealed class DeviceWatcher : IDisposable
{
    private readonly SniClient _client;
    private readonly Config _config;
    private readonly CancellationTokenSource _cts = new();
    private Task? _loop;

    private string? _currentUri;
    private int _missCount;

    /// <summary>Fired with the device URI when a usable device is first seen.</summary>
    public event Action<DevicesResponse.Types.Device>? Attached;

    /// <summary>Fired with the device URI when the device is considered gone.</summary>
    public event Action<string>? Detached;

    public DeviceWatcher(SniClient client, Config config)
    {
        _client = client;
        _config = config;
    }

    public void Start() => _loop ??= Task.Run(() => LoopAsync(_cts.Token));

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await PollOnceAsync(ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                Log.Warn($"device poll failed: {Describe(ex)}");
            }

            try { await Task.Delay(_config.PollIntervalMs, ct); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task PollOnceAsync(CancellationToken ct)
    {
        var devices = await _client.ListFilesystemDevicesAsync(ct);

        if (_currentUri is null)
        {
            // Looking for a device to attach.
            var dev = devices.FirstOrDefault();
            if (dev is not null)
            {
                _currentUri = dev.Uri;
                _missCount = 0;
                Log.Info($"device attached: {dev.DisplayName} ({dev.Uri})");
                Attached?.Invoke(dev);
            }
            return;
        }

        // We have a mounted device; confirm it is still present.
        bool stillPresent = devices.Any(d => d.Uri == _currentUri);
        if (stillPresent)
        {
            _missCount = 0;
            return;
        }

        if (++_missCount >= _config.DetachDebounceCount)
        {
            var gone = _currentUri;
            _currentUri = null;
            _missCount = 0;
            Log.Info($"device detached: {gone}");
            Detached?.Invoke(gone);
        }
    }

    /// <summary>Flatten an exception chain so wrapped initializer failures are visible.</summary>
    private static string Describe(Exception ex)
    {
        var parts = new List<string>();
        for (Exception? e = ex; e is not null; e = e.InnerException)
            parts.Add($"{e.GetType().Name}: {e.Message}");
        var s = string.Join("  -->  ", parts);
        // Include the innermost stack trace when verbose, to pinpoint failures.
        if (Log.Verbose)
        {
            Exception inner = ex;
            while (inner.InnerException is not null) inner = inner.InnerException;
            s += "\n" + inner.StackTrace;
        }
        return s;
    }

    public void Dispose()
    {
        _cts.Cancel();
        try { _loop?.Wait(TimeSpan.FromSeconds(5)); } catch { /* shutting down */ }
        _cts.Dispose();
    }
}
