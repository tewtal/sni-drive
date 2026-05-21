using System.Security.AccessControl;
using Fsp;
using SNI;
using SniDrive.Sni;
using FileInfo = Fsp.Interop.FileInfo;
using VolumeInfo = Fsp.Interop.VolumeInfo;

namespace SniDrive.Fs;

/// <summary>
/// WinFsp filesystem backed by SNI's filesystem/control gRPC services. Each
/// open handle is a <see cref="FileNode"/>; file contents are buffered and
/// flushed whole-file on close (see <see cref="FileNode"/> for the rationale).
///
/// WinFsp invokes these callbacks synchronously, so we block on the async gRPC
/// calls. SNI serializes device access internally, so concurrency here is
/// naturally bounded by the single USB device.
/// </summary>
public sealed class SnesFileSystem : FileSystemBase
{
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x10;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x80;
    // Win32 access-right bit: the open grants permission to read file data.
    private const uint FILE_READ_DATA = 0x0001;
    // Win32 access-right bits: the open grants permission to write/append data.
    private const uint FILE_WRITE_DATA = 0x0002;
    private const uint FILE_APPEND_DATA = 0x0004;
    // NTSTATUS value used when a hidden control rename intentionally has a side
    // effect but is not a supported real filesystem rename.
    private const int STATUS_NOT_SUPPORTED_LOCAL = unchecked((int)0xC00000BB);
    // Nominal capacity reported to Explorer. SNI does not expose real SD
    // free/total space, so we advertise a fixed large size.
    private const ulong NominalCapacity = 32UL * 1024 * 1024 * 1024; // 32 GB
    private static readonly TimeSpan BootRenameDedupWindow = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BootRenameDelay = TimeSpan.FromMilliseconds(250);

    private readonly SniClient _client;
    private readonly string _uri;
    private readonly Config _config;
    private readonly DirCache _dirCache;
    private readonly ContentCache _contentCache;
    private readonly Dictionary<string, DateTime> _recentBootRenames = new(StringComparer.OrdinalIgnoreCase);

    public SnesFileSystem(SniClient client, string uri, Config config)
    {
        _client = client;
        _uri = uri;
        _config = config;
        _dirCache = new DirCache(config.DirCacheTtlMs);
        _contentCache = new ContentCache(config.ContentCacheTtlMs, config.ContentCacheBudgetBytes);
    }

    // --- path helpers -------------------------------------------------------

    /// <summary>Convert a Windows path ("\o2\rom.sfc") to an SNI path ("/o2/rom.sfc").</summary>
    private static string ToSnesPath(string winPath)
    {
        var p = winPath.Replace('\\', '/');
        if (!p.StartsWith('/')) p = "/" + p;
        if (p.Length > 1 && p.EndsWith('/')) p = p.TrimEnd('/');
        return p;
    }

    private static string ParentOf(string snesPath)
    {
        int i = snesPath.LastIndexOf('/');
        return i <= 0 ? "/" : snesPath[..i];
    }

    private static string NameOf(string snesPath)
    {
        int i = snesPath.LastIndexOf('/');
        return snesPath[(i + 1)..];
    }

    private static bool HasFileWriteAccess(uint grantedAccess)
        => (grantedAccess & (FILE_WRITE_DATA | FILE_APPEND_DATA)) != 0;

    private static bool TryGetVirtualCommand(string snesPath, out VirtualFileCommand command)
    {
        if (string.Equals(snesPath, "/reset.sni", StringComparison.OrdinalIgnoreCase))
        {
            command = VirtualFileCommand.ResetSystem;
            return true;
        }

        if (string.Equals(snesPath, "/menu.sni", StringComparison.OrdinalIgnoreCase))
        {
            command = VirtualFileCommand.ResetToMenu;
            return true;
        }

        command = VirtualFileCommand.None;
        return false;
    }

    private static bool IsBootRename(string from, string to)
        => string.Equals(to, from + ".boot", StringComparison.OrdinalIgnoreCase);

    private bool TryReserveBootRename(string snesPath)
    {
        var now = DateTime.UtcNow;
        lock (_recentBootRenames)
        {
            foreach (var stale in _recentBootRenames
                .Where(kvp => now - kvp.Value > BootRenameDedupWindow)
                .Select(kvp => kvp.Key)
                .ToList())
            {
                _recentBootRenames.Remove(stale);
            }

            if (_recentBootRenames.TryGetValue(snesPath, out var last)
                && now - last <= BootRenameDedupWindow)
            {
                return false;
            }

            _recentBootRenames[snesPath] = now;
            return true;
        }
    }

    private void QueueBootFile(string snesPath)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Let the rename rejection get back to Windows before BootFile
                // resets/boots the device and Explorer refreshes the handle.
                await Task.Delay(BootRenameDelay);
                Log.Info($"BootFile {snesPath} (via .boot rename)");
                await _client.BootFileAsync(_uri, snesPath);
            }
            catch (Exception ex)
            {
                Log.Warn($"boot {snesPath} failed: {ex.Message}");
            }
        });
    }

    /// <summary>Block on an async gRPC call inside a synchronous WinFsp callback.</summary>
    private static T Wait<T>(Task<T> t) => t.GetAwaiter().GetResult();
    private static void Wait(Task t) => t.GetAwaiter().GetResult();

    // --- directory lookup, with cache ---------------------------------------

    private IReadOnlyList<DirEntry> ReadDir(string snesPath)
    {
        if (_dirCache.TryGet(snesPath, out var cached)) return cached;
        Log.Debug($"ReadDirectory {snesPath}");
        var entries = Wait(_client.ReadDirectoryAsync(_uri, snesPath));
        _dirCache.Put(snesPath, entries);
        return entries;
    }

    /// <summary>Find the entry for a path, or null if it does not exist.</summary>
    private DirEntry? Lookup(string snesPath)
    {
        if (snesPath == "/") return new DirEntry { Name = "", Type = DirEntryType.Directory };
        var parent = ParentOf(snesPath);
        var name = NameOf(snesPath);
        try
        {
            return ReadDir(parent).FirstOrDefault(
                e => string.Equals(e.Name, name, StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex)
        {
            Log.Debug($"lookup {snesPath} failed: {ex.Message}");
            return null;
        }
    }

    private static void FillFileInfo(out FileInfo info, bool isDir, ulong size)
    {
        info = default;
        info.FileAttributes = isDir ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
        info.FileSize = isDir ? 0 : size;
        info.AllocationSize = (info.FileSize + 511) / 512 * 512;
        // SNI exposes no timestamps; report "now" so Explorer is happy.
        ulong now = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        info.CreationTime = info.LastAccessTime = info.LastWriteTime = info.ChangeTime = now;
    }

    // --- FileSystemBase overrides -------------------------------------------

    public override int Init(object host0)
    {
        var host = (FileSystemHost)host0;
        host.SectorSize = 512;
        host.SectorsPerAllocationUnit = 1;
        host.MaxComponentLength = 255;
        host.FileInfoTimeout = 1000;
        host.CaseSensitiveSearch = false;
        host.CasePreservedNames = true;
        host.UnicodeOnDisk = true;
        host.PersistentAcls = false;
        host.PostCleanupWhenModifiedOnly = true;
        host.VolumeCreationTime = (ulong)DateTime.UtcNow.ToFileTimeUtc();
        host.VolumeSerialNumber = 0x5D2_5E5;
        return STATUS_SUCCESS;
    }

    public override int GetVolumeInfo(out VolumeInfo volumeInfo)
    {
        volumeInfo = default;
        volumeInfo.TotalSize = NominalCapacity;
        volumeInfo.FreeSize = NominalCapacity / 2;
        volumeInfo.SetVolumeLabel(_config.VolumeLabel);
        return STATUS_SUCCESS;
    }

    public override int GetSecurityByName(
        string fileName, out uint fileAttributes, ref byte[] securityDescriptor)
    {
        var snes = ToSnesPath(fileName);
        var entry = Lookup(snes);
        if (entry is null)
        {
            fileAttributes = 0;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }
        fileAttributes = entry.Type == DirEntryType.Directory
            ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;
        return STATUS_SUCCESS;
    }

    public override int Open(
        string fileName, uint createOptions, uint grantedAccess,
        out object? fileNode, out object? fileDesc, out FileInfo fileInfo, out string? normalizedName)
    {
        fileDesc = null;
        normalizedName = null;
        var snes = ToSnesPath(fileName);
        var entry = Lookup(snes);
        if (entry is null)
        {
            fileNode = null;
            fileInfo = default;
            return STATUS_OBJECT_NAME_NOT_FOUND;
        }

        bool isDir = entry.Type == DirEntryType.Directory;
        var virtualCommand = VirtualFileCommand.None;
        if (!isDir && HasFileWriteAccess(grantedAccess))
            TryGetVirtualCommand(snes, out virtualCommand);
        var node = new FileNode { Path = snes, IsDirectory = isDir, VirtualCommand = virtualCommand };

        if (virtualCommand != VirtualFileCommand.None)
        {
            Log.Debug($"Open virtual command file {snes}");
            fileNode = node;
            FillFileInfo(out fileInfo, false, 0);
            return STATUS_SUCCESS;
        }

        // SNI's ReadDirectory carries no size, and Explorer decides how many
        // bytes to copy from the size we report at open time. We must report a
        // correct size, but we want to AVOID fetching the whole file just to
        // learn it — especially for overwrites, where the content is about to be
        // discarded.
        //
        // Strategy:
        //   - If we already know the size (cached from a prior fetch/write),
        //     report it with no I/O. This is the common case for your
        //     edit/overwrite loop and makes repeated overwrites do zero GetFile.
        //   - Otherwise fall back to a one-time fetch to discover the size.
        //     Content is then cached, so the actual read won't re-fetch.
        // An Overwrite callback (below) resets the buffer so even a first-time
        // overwrite of a never-seen file won't pay for a content fetch beyond
        // this size probe.
        ulong size = 0;
        if (!isDir)
        {
            if (_contentCache.TryGetSize(node.Path, out var known))
            {
                size = (ulong)known;
            }
            else if ((grantedAccess & FILE_READ_DATA) != 0)
            {
                // Only pay for a size-probe fetch when the open actually grants
                // read access. Deletes and pure-write/overwrite opens don't read
                // the data, so fetching the whole file just to delete or replace
                // it would be wasted USB time. For those we report size 0; the
                // operation (RemoveFile / Overwrite+PutFile) doesn't need it.
                try
                {
                    EnsureLoaded(node);
                    size = (ulong)node.Length;
                }
                catch (Exception ex)
                {
                    Log.Warn($"open {snes}: GetFile failed: {ex.Message}");
                }
            }
        }

        fileNode = node;
        FillFileInfo(out fileInfo, isDir, size);
        return STATUS_SUCCESS;
    }

    public override int Overwrite(
        object fileNode0, object fileDesc, uint fileAttributes,
        bool replaceFileAttributes, ulong allocationSize, out FileInfo fileInfo)
    {
        // Overwrite/supersede disposition: the existing contents are being
        // thrown away. Reset to an empty, dirty buffer WITHOUT fetching the old
        // bytes — this is the fast path for overwriting a file for testing.
        var node = (FileNode)fileNode0;
        if (node.VirtualCommand != VirtualFileCommand.None)
        {
            node.InitEmpty();
            Log.Debug($"Overwrite virtual command file {node.Path}");
            FillFileInfo(out fileInfo, false, 0);
            return STATUS_SUCCESS;
        }

        node.InitEmpty();
        Log.Debug($"Overwrite {node.Path} (truncated, no fetch)");
        FillFileInfo(out fileInfo, false, 0);
        return STATUS_SUCCESS;
    }

    public override int Create(
        string fileName, uint createOptions, uint grantedAccess, uint fileAttributes,
        byte[] securityDescriptor, ulong allocationSize,
        out object? fileNode, out object? fileDesc, out FileInfo fileInfo, out string? normalizedName)
    {
        fileDesc = null;
        normalizedName = null;
        var snes = ToSnesPath(fileName);
        bool isDir = (createOptions & FILE_DIRECTORY_FILE) != 0;
        if (!isDir && TryGetVirtualCommand(snes, out var command))
        {
            var virtualNode = new FileNode
            {
                Path = snes,
                IsDirectory = false,
                VirtualCommand = command,
            };
            virtualNode.InitEmpty();
            fileNode = virtualNode;
            FillFileInfo(out fileInfo, false, 0);
            _dirCache.Invalidate(ParentOf(snes));
            Log.Debug($"Create virtual command file {snes}");
            return STATUS_SUCCESS;
        }

        try
        {
            if (isDir)
            {
                try
                {
                    Wait(_client.MakeDirectoryAsync(_uri, snes));
                }
                catch (Exception ex)
                {
                    // The FXPak's mkdir errors if the directory already exists.
                    // Treat an already-present directory as success (idempotent),
                    // which is what callers like Explorer's copy expect.
                    _dirCache.Invalidate(ParentOf(snes));
                    var existing = Lookup(snes);
                    if (existing?.Type == DirEntryType.Directory)
                    {
                        Log.Debug($"mkdir {snes}: already exists, treating as success");
                    }
                    else
                    {
                        throw new Exception($"mkdir failed: {ex.Message}", ex);
                    }
                }
            }
            _dirCache.Invalidate(ParentOf(snes));
        }
        catch (Exception ex)
        {
            Log.Warn($"create {snes} failed: {ex.Message}");
            fileNode = null;
            fileInfo = default;
            return STATUS_ACCESS_DENIED;
        }

        var node = new FileNode { Path = snes, IsDirectory = isDir };
        if (!isDir) node.InitEmpty(); // empty file; PutFile happens on cleanup
        fileNode = node;
        FillFileInfo(out fileInfo, isDir, 0);
        return STATUS_SUCCESS;
    }

    public override int GetFileInfo(object fileNode0, object fileDesc, out FileInfo fileInfo)
    {
        var node = (FileNode)fileNode0;
        if (node.VirtualCommand != VirtualFileCommand.None)
        {
            FillFileInfo(out fileInfo, false, 0);
            return STATUS_SUCCESS;
        }

        // Prefer the live buffer; otherwise a cached known size; else 0.
        ulong size = node.Loaded
            ? (ulong)node.Length
            : (_contentCache.TryGetSize(node.Path, out var known) ? (ulong)known : 0);
        FillFileInfo(out fileInfo, node.IsDirectory, size);
        return STATUS_SUCCESS;
    }

    public override int Read(
        object fileNode0, object fileDesc, IntPtr buffer, ulong offset, uint length, out uint bytesTransferred)
    {
        var node = (FileNode)fileNode0;
        if (node.VirtualCommand != VirtualFileCommand.None)
        {
            bytesTransferred = 0;
            return STATUS_END_OF_FILE;
        }

        EnsureLoaded(node);
        bytesTransferred = (uint)node.ReadInto(buffer, offset, length);
        if (bytesTransferred == 0 && offset >= (ulong)node.Length)
            return STATUS_END_OF_FILE;
        return STATUS_SUCCESS;
    }

    private void EnsureLoaded(FileNode node)
    {
        if (node.Loaded || node.IsDirectory) return;

        // Serve from the shared content cache if a recent fetch exists, so the
        // repeated opens Explorer issues during one copy don't each re-pull the
        // whole file over USB.
        if (_contentCache.TryGet(node.Path, out var cached))
        {
            Log.Debug($"GetFile {node.Path} (cache hit, {cached.Length} bytes)");
            node.SetLoaded(cached);
            return;
        }

        Log.Debug($"GetFile {node.Path}");
        var data = Wait(_client.GetFileAsync(_uri, node.Path));
        node.SetLoaded(data);
        _contentCache.Put(node.Path, data);
    }

    public override int Write(
        object fileNode0, object fileDesc, IntPtr buffer, ulong offset, uint length,
        bool writeToEndOfFile, bool constrainedIo,
        out uint bytesTransferred, out FileInfo fileInfo)
    {
        var node = (FileNode)fileNode0;
        if (node.VirtualCommand != VirtualFileCommand.None)
        {
            node.MarkVirtualWrite();
            bytesTransferred = length;
            FillFileInfo(out fileInfo, false, 0);
            return STATUS_SUCCESS;
        }

        // For a partial overwrite of an existing file we must have current
        // contents first; for a brand-new/truncated file the buffer is already
        // authoritative.
        if (!node.Loaded) EnsureLoaded(node);

        ulong writeOffset = writeToEndOfFile ? (ulong)node.Length : offset;
        if (constrainedIo && writeOffset >= (ulong)node.Length)
        {
            bytesTransferred = 0;
            FillFileInfo(out fileInfo, false, (ulong)node.Length);
            return STATUS_SUCCESS;
        }

        node.Write(buffer, writeOffset, length);
        bytesTransferred = length;
        FillFileInfo(out fileInfo, false, (ulong)node.Length);
        return STATUS_SUCCESS;
    }

    public override int SetFileSize(
        object fileNode0, object fileDesc, ulong newSize, bool setAllocationSize, out FileInfo fileInfo)
    {
        var node = (FileNode)fileNode0;
        if (node.VirtualCommand != VirtualFileCommand.None)
        {
            node.MarkVirtualWrite();
            FillFileInfo(out fileInfo, false, 0);
            return STATUS_SUCCESS;
        }

        if (!setAllocationSize)
        {
            if (!node.Loaded) EnsureLoaded(node);
            node.SetSize(newSize);
        }
        FillFileInfo(out fileInfo, false, (ulong)node.Length);
        return STATUS_SUCCESS;
    }

    public override int Flush(object fileNode0, object fileDesc, out FileInfo fileInfo)
    {
        if (fileNode0 is FileNode node)
        {
            FlushNode(node);
            FillFileInfo(out fileInfo, node.IsDirectory, (ulong)node.Length);
        }
        else
        {
            fileInfo = default;
        }
        return STATUS_SUCCESS;
    }

    private void FlushNode(FileNode node)
    {
        if (node.IsDirectory) return;
        if (node.VirtualCommand != VirtualFileCommand.None)
        {
            if (!node.TryConsumeVirtualCommand()) return;
            Log.Info($"virtual command {node.Path}: {DescribeVirtualCommand(node.VirtualCommand)}");
            ExecuteVirtualCommand(node.VirtualCommand);
            _dirCache.Invalidate(ParentOf(node.Path));
            return;
        }

        var data = node.TakeForFlush();
        if (data is null) return;
        Log.Debug($"PutFile {node.Path} ({data.Length} bytes)");
        Wait(_client.PutFileAsync(_uri, node.Path, data));
        _dirCache.Invalidate(ParentOf(node.Path));
        // Refresh the cache with what we just wrote so a re-read is consistent.
        _contentCache.Put(node.Path, data);
    }

    private void ExecuteVirtualCommand(VirtualFileCommand command)
    {
        switch (command)
        {
            case VirtualFileCommand.ResetSystem:
                Wait(_client.ResetSystemAsync(_uri));
                break;
            case VirtualFileCommand.ResetToMenu:
                Wait(_client.ResetToMenuAsync(_uri));
                break;
        }
    }

    private static string DescribeVirtualCommand(VirtualFileCommand command)
        => command switch
        {
            VirtualFileCommand.ResetSystem => "ResetSystem",
            VirtualFileCommand.ResetToMenu => "ResetToMenu",
            _ => command.ToString(),
        };

    public override void Cleanup(
        object fileNode0, object fileDesc, string fileName, uint flags)
    {
        var node = (FileNode)fileNode0;

        Log.Debug($"Cleanup {node.Path} flags=0x{flags:X} delete={(flags & CleanupDelete) != 0}");

        if (node.VirtualCommand != VirtualFileCommand.None)
        {
            if ((flags & CleanupDelete) == 0)
            {
                try { FlushNode(node); }
                catch (Exception ex) { Log.Warn($"virtual command {node.Path} failed: {ex.Message}"); }
            }
            _dirCache.Invalidate(ParentOf(node.Path));
            return;
        }

        if ((flags & CleanupDelete) != 0)
        {
            try
            {
                Log.Debug($"RemoveFile {node.Path} (isDir={node.IsDirectory})");
                Wait(_client.RemoveFileAsync(_uri, node.Path));
                _dirCache.Invalidate(ParentOf(node.Path));
                _contentCache.Invalidate(node.Path);
                if (node.IsDirectory) _dirCache.Invalidate(node.Path);
            }
            catch (Exception ex)
            {
                Log.Warn($"remove {node.Path} failed: {ex.Message}");
            }
            return;
        }

        // Whole-file flush on last cleanup (PostCleanupWhenModifiedOnly means we
        // only get here when the handle was modified).
        try { FlushNode(node); }
        catch (Exception ex) { Log.Warn($"flush {node.Path} failed: {ex.Message}"); }
    }

    public override void Close(object fileNode0, object fileDesc)
    {
        // Nothing extra: buffers are released with the node by the GC.
    }

    public override int CanDelete(object fileNode0, object fileDesc, string fileName)
    {
        var node = (FileNode)fileNode0;
        if (node.IsDirectory)
        {
            // Refuse to delete non-empty directories (NTFS semantics).
            // The FXPak's ReadDirectory always returns the "." and ".." pseudo
            // entries, so they must be excluded or every directory looks
            // non-empty and can never be deleted.
            try
            {
                int real = ReadDir(node.Path).Count(e => !IsDotEntry(e.Name));
                Log.Debug($"CanDelete {node.Path} (dir, {real} real entries)");
                if (real > 0) return STATUS_DIRECTORY_NOT_EMPTY;
            }
            catch { /* treat unreadable as deletable */ }
        }
        else
        {
            Log.Debug($"CanDelete {node.Path} (file)");
        }
        return STATUS_SUCCESS;
    }

    private static bool IsDotEntry(string name) => name is "." or "..";

    public override int Rename(
        object fileNode0, object fileDesc, string fileName, string newFileName, bool replaceIfExists)
    {
        var node = (FileNode)fileNode0;

        // Use the node's real stored path as the source, not the name WinFsp
        // hands us: with case-insensitive search WinFsp may pass an upcased
        // form (e.g. /TEST/MMR.SMC) that the case-sensitive FAT card rejects.
        var from = node.Path;
        var to = ToSnesPath(newFileName);

        if (!node.IsDirectory && IsBootRename(from, to))
        {
            if (TryReserveBootRename(from))
            {
                QueueBootFile(from);
            }
            else
            {
                Log.Debug($"BootFile {from} suppressed duplicate .boot rename");
            }

            _dirCache.Invalidate(ParentOf(from));
            // The boot command is the intended side effect; reject the rename so
            // the SD-card filename remains unchanged and Windows refreshes back
            // to the original name.
            return STATUS_NOT_SUPPORTED_LOCAL;
        }

        // The FXPak's mv only renames a file within its existing folder; it
        // cannot move between folders. Reject cross-folder renames with a
        // status that makes Explorer fall back to copy+delete.
        if (!string.Equals(ParentOf(from), ParentOf(to), StringComparison.OrdinalIgnoreCase))
        {
            Log.Warn($"rename across folders not supported: {from} -> {to}");
            return STATUS_NOT_SAME_DEVICE;
        }

        // SNI/fxpak expects newFilename to be a BARE filename, not a full path.
        var newName = NameOf(to);

        try
        {
            Wait(_client.RenameFileAsync(_uri, from, newName));
            node.Path = to;
            _dirCache.Invalidate(ParentOf(from));
            _dirCache.Invalidate(ParentOf(to));
            _contentCache.Invalidate(from);
            _contentCache.Invalidate(to);
            return STATUS_SUCCESS;
        }
        catch (Exception ex)
        {
            Log.Warn($"rename {from} -> {newName} failed: {ex.Message}");
            return STATUS_ACCESS_DENIED;
        }
    }

    public override bool ReadDirectoryEntry(
        object fileNode0, object fileDesc, string? pattern, string? marker,
        ref object? context, out string? fileName, out FileInfo fileInfo)
    {
        var node = (FileNode)fileNode0;

        // Build the enumeration once, on first call for this handle.
        if (context is not IEnumerator<(string Name, bool IsDir)> en)
        {
            var items = new List<(string Name, bool IsDir)>
            {
                (".", true),
                ("..", true),
            };
            try
            {
                // The FXPak returns its own "." / ".." entries; skip them since
                // we already emit the canonical pair above (avoids duplicates).
                foreach (var e in ReadDir(node.Path))
                    if (!IsDotEntry(e.Name))
                        items.Add((e.Name, e.Type == DirEntryType.Directory));
            }
            catch (Exception ex)
            {
                Log.Warn($"readdir {node.Path} failed: {ex.Message}");
            }

            // Honor the resume marker WinFsp passes for paged enumeration.
            IEnumerable<(string Name, bool IsDir)> seq = items;
            if (marker is not null)
                seq = items.SkipWhile(i => !string.Equals(i.Name, marker, StringComparison.OrdinalIgnoreCase)).Skip(1);

            en = seq.GetEnumerator();
            context = en;
        }

        if (en.MoveNext())
        {
            var cur = en.Current;
            fileName = cur.Name;
            FillFileInfo(out fileInfo, cur.IsDir, 0);
            return true;
        }

        fileName = null;
        fileInfo = default;
        return false;
    }
}
