using SNI;

namespace SniDrive.Fs;

/// <summary>
/// Short-TTL cache of <c>ReadDirectory</c> results. Explorer stats paths
/// aggressively; without this every navigation would issue many round-trips
/// over slow USB. Entries are invalidated explicitly on mutation.
/// </summary>
public sealed class DirCache
{
    private sealed record Entry(IReadOnlyList<DirEntry> Items, long ExpiresTicks);

    private readonly Dictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();
    private readonly long _ttlTicks;

    public DirCache(int ttlMs) => _ttlTicks = TimeSpan.FromMilliseconds(ttlMs).Ticks;

    public bool TryGet(string path, out IReadOnlyList<DirEntry> items)
    {
        lock (_lock)
        {
            if (_cache.TryGetValue(path, out var e) && DateTime.UtcNow.Ticks < e.ExpiresTicks)
            {
                items = e.Items;
                return true;
            }
        }
        items = Array.Empty<DirEntry>();
        return false;
    }

    public void Put(string path, IReadOnlyList<DirEntry> items)
    {
        lock (_lock)
            _cache[path] = new Entry(items, DateTime.UtcNow.Ticks + _ttlTicks);
    }

    /// <summary>Invalidate a directory listing (call on any mutation within it).</summary>
    public void Invalidate(string path)
    {
        lock (_lock) _cache.Remove(path);
    }

    public void Clear()
    {
        lock (_lock) _cache.Clear();
    }
}
