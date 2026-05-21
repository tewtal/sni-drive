namespace SniDrive.Fs;

public enum VirtualFileCommand
{
    None,
    ResetSystem,
    ResetToMenu,
}

/// <summary>
/// Per-open-handle state for a file or directory. WinFsp hands this back to us
/// as the <c>FileNode</c> context on every callback for the handle.
///
/// For files we follow a buffer-and-flush model: the whole file is fetched once
/// on first read (SNI only does whole-file GetFile), reads are served from the
/// buffer, writes mutate the buffer and mark it dirty, and a single PutFile
/// uploads it on cleanup/close. This matches SNI's whole-file semantics and
/// avoids re-uploading on every 64 KB write Explorer issues.
/// </summary>
public sealed class FileNode
{
    /// <summary>
    /// SD-card path, normalized to forward slashes, leading slash, e.g. "/o2/rom.sfc".
    /// Mutable so Rename can update the node in place.
    /// </summary>
    public required string Path { get; set; }

    public bool IsDirectory { get; init; }

    public VirtualFileCommand VirtualCommand { get; init; }

    /// <summary>File contents once loaded. Null until first read or for freshly created files.</summary>
    private byte[]? _data;

    /// <summary>Set when the buffer differs from what is on the card.</summary>
    public bool Dirty { get; private set; }

    private bool _virtualCommandExecuted;

    /// <summary>True once <see cref="_data"/> has been populated (fetched or created).</summary>
    public bool Loaded => _data is not null;

    private readonly object _lock = new();

    public long Length
    {
        get { lock (_lock) return _data?.LongLength ?? 0; }
    }

    /// <summary>Mark a freshly created file as having empty, dirty content.</summary>
    public void InitEmpty()
    {
        lock (_lock)
        {
            _data = Array.Empty<byte>();
            Dirty = true;
        }
    }

    /// <summary>Record a write to a virtual command file without retaining data.</summary>
    public void MarkVirtualWrite()
    {
        lock (_lock)
        {
            Dirty = true;
        }
    }

    /// <summary>Consume a pending virtual command exactly once per open handle.</summary>
    public bool TryConsumeVirtualCommand()
    {
        lock (_lock)
        {
            if (VirtualCommand == VirtualFileCommand.None || _virtualCommandExecuted || !Dirty)
                return false;
            _virtualCommandExecuted = true;
            Dirty = false;
            return true;
        }
    }

    /// <summary>Populate the buffer from a GetFile result. Not dirty.</summary>
    public void SetLoaded(byte[] data)
    {
        lock (_lock)
        {
            _data = data;
            Dirty = false;
        }
    }

    public int ReadInto(IntPtr buffer, ulong offset, uint length)
    {
        lock (_lock)
        {
            var data = _data ?? Array.Empty<byte>();
            if (offset >= (ulong)data.LongLength) return 0;
            int n = (int)Math.Min(length, (ulong)data.LongLength - offset);
            System.Runtime.InteropServices.Marshal.Copy(data, (int)offset, buffer, n);
            return n;
        }
    }

    public void Write(IntPtr buffer, ulong offset, uint length)
    {
        lock (_lock)
        {
            var data = _data ?? Array.Empty<byte>();
            ulong end = offset + length;
            if (end > (ulong)data.LongLength)
            {
                var grown = new byte[end];
                Array.Copy(data, grown, data.Length);
                data = grown;
            }
            var tmp = new byte[length];
            System.Runtime.InteropServices.Marshal.Copy(buffer, tmp, 0, (int)length);
            Array.Copy(tmp, 0, data, (long)offset, length);
            _data = data;
            Dirty = true;
        }
    }

    public void SetSize(ulong newSize)
    {
        lock (_lock)
        {
            var data = _data ?? Array.Empty<byte>();
            if ((ulong)data.LongLength == newSize) return;
            var resized = new byte[newSize];
            Array.Copy(data, resized, Math.Min(data.LongLength, (long)newSize));
            _data = resized;
            Dirty = true;
        }
    }

    /// <summary>Snapshot the buffer for upload and clear the dirty flag.</summary>
    public byte[]? TakeForFlush()
    {
        lock (_lock)
        {
            if (!Dirty || _data is null) return null;
            Dirty = false;
            return _data;
        }
    }
}
