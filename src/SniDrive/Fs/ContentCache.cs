namespace SniDrive.Fs;

/// <summary>
/// Path-keyed cache of whole-file contents, shared across open handles.
///
/// SNI only supports whole-file GetFile, and Explorer opens a file several
/// times during a single copy (stat for size, then one or more times to read).
/// Without a shared cache each open re-fetches the entire file over USB — for
/// an 8 MB ROM that is ~45 s per open, so a copy "calculates" then stalls
/// while Explorer silently refetches. This cache makes the card read happen at
/// most once per file within the TTL.
///
/// Entries are evicted on any mutation of that path (write/delete/rename) so we
/// never serve stale bytes, and on a total-size budget to bound memory.
/// </summary>
public sealed class ContentCache
{
    private sealed class Entry
    {
        public required byte[] Data;
        public long ExpiresTicks;
        public long LastUsedTicks;
    }

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);

    // Known file sizes, kept independently of the content cache. Content is
    // evicted under memory pressure / TTL, but a size is cheap to remember and
    // lets Open report a correct size without re-fetching the bytes — the key
    // to fast repeated overwrites and instant directory size columns.
    private readonly Dictionary<string, long> _sizes = new(StringComparer.OrdinalIgnoreCase);

    private readonly object _lock = new();
    private readonly long _ttlTicks;
    private readonly long _budgetBytes;
    private long _totalBytes;

    public ContentCache(int ttlMs, long budgetBytes)
    {
        _ttlTicks = TimeSpan.FromMilliseconds(ttlMs).Ticks;
        _budgetBytes = budgetBytes;
    }

    public bool TryGet(string path, out byte[] data)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var e) && DateTime.UtcNow.Ticks < e.ExpiresTicks)
            {
                e.LastUsedTicks = DateTime.UtcNow.Ticks;
                data = e.Data;
                return true;
            }
        }
        data = Array.Empty<byte>();
        return false;
    }

    public void Put(string path, byte[] data)
    {
        lock (_lock)
        {
            if (_entries.TryGetValue(path, out var old))
                _totalBytes -= old.Data.LongLength;

            _entries[path] = new Entry
            {
                Data = data,
                ExpiresTicks = DateTime.UtcNow.Ticks + _ttlTicks,
                LastUsedTicks = DateTime.UtcNow.Ticks,
            };
            _totalBytes += data.LongLength;
            _sizes[path] = data.LongLength;
            EvictIfOverBudget();
        }
    }

    /// <summary>True (with size) if we know this file's size without a fetch.</summary>
    public bool TryGetSize(string path, out long size)
    {
        lock (_lock) return _sizes.TryGetValue(path, out size);
    }

    /// <summary>Record a known size without caching content (e.g. after a write we discarded).</summary>
    public void PutSize(string path, long size)
    {
        lock (_lock) _sizes[path] = size;
    }

    public void Invalidate(string path)
    {
        lock (_lock)
        {
            if (_entries.Remove(path, out var e))
                _totalBytes -= e.Data.LongLength;
            _sizes.Remove(path);
        }
    }

    private void EvictIfOverBudget()
    {
        if (_totalBytes <= _budgetBytes) return;
        // Drop least-recently-used entries until back under budget.
        foreach (var kv in _entries.OrderBy(k => k.Value.LastUsedTicks).ToList())
        {
            if (_totalBytes <= _budgetBytes) break;
            _totalBytes -= kv.Value.Data.LongLength;
            _entries.Remove(kv.Key);
        }
    }
}
