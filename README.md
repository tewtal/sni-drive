# sni-drive

Experimental Windows utility for mounting an **sd2snes / FXPak Pro** SD card as
a regular Windows drive letter through [SNI](https://github.com/alttpo/sni).

The core workflow works, but it has not been broadly hardware-tested yet. Keep
backups of anything important on the SD card and verify behavior on non-critical
data first.

`sni-drive` uses SNI's gRPC `DeviceFilesystem` and `DeviceControl` services over
USB (usb2snes protocol).

When an sd2snes/FXPak is connected and SNI is running, `sni-drive` mounts the SD
card at a drive letter (default `S:\`). You can then browse, copy ROMs, create
folders, rename, and delete files in Explorer or any program — the operations are
translated to SNI's `ReadDirectory` / `GetFile` / `PutFile` / `MakeDirectory` /
`RemoveFile` / `RenameFile` gRPC calls. A few control shortcuts are also exposed:
renaming a ROM by appending `.boot` boots it without renaming it, and writing
`reset.sni` or `menu.sni` in the root sends SNI reset/reset-to-menu commands
without creating those files. Unplug the device and the drive
disappears; plug it back in and it remounts automatically.

## Requirements

- **Windows x64**.
- **[WinFsp](https://winfsp.dev/) runtime** installed (free, ~2 MB). `sni-drive`
  is a user-mode filesystem that runs on top of WinFsp.
- **[SNI](https://github.com/alttpo/sni) running** with an sd2snes/FXPak Pro
  connected over USB. SNI exposes its gRPC server on `localhost:8191` by default.
- **.NET 8 runtime** (or build self-contained — see below).

## Usage

**Just double-click `sni-drive.exe`.** By default it runs in the background with
a system-tray icon and no console window: it watches for the device and mounts
the drive automatically when one appears.

Right-click the tray icon for:

- **mount status** (e.g. "Mounted at S:\")
- **Show console / Hide console** — open a log window on demand
- **Verbose logging** — toggle detailed per-operation logging live (with the
  console open you see each `ReadDirectory` / `GetFile` / `PutFile`)
- **Exit**

For command-line use (output appears in the terminal you launched from):

```
sni-drive [options]

Options:
  --drive <letter>     Drive letter to mount (default: S)
  --endpoint <addr>    SNI gRPC endpoint (default: http://localhost:8191)
  --label <name>       Volume label (default: FXPAK)
  --poll <ms>          Device poll interval in ms (default: 2000)
  --tray               Run in the background with a tray icon (default)
  --console            Run in the foreground attached to the console
  --selftest           List SNI devices and exit (no mount) — use this first
  --verbose, -v        Verbose logging of filesystem operations
  --help, -h           Show help
```

### First run

1. Start SNI, connect your FXPak.
2. Confirm `sni-drive` can see it (from a terminal):
   ```
   sni-drive --selftest
   ```
   You should see a line like `FX Pak Pro ... uri=fxpakpro://...`.
3. Mount it — either double-click `sni-drive.exe` (tray, background) or run in
   the foreground:
   ```
   sni-drive --console --drive S
   ```
   Open `S:\` in Explorer.

## Building

For development (fast, framework-dependent — needs .NET on this machine):

```
dotnet build -c Release
dotnet run --project src/SniDrive/SniDrive.csproj -- --selftest
```

### Self-contained, trimmed single .exe

The publish settings live in the `.csproj`, so a bare publish produces a
self-contained, trimmed, single-file build with the .NET runtime bundled — no
.NET install needed on the target machine (only the WinFsp runtime):

```
dotnet publish src/SniDrive/SniDrive.csproj -c Release -o dist
```

This yields **two files** in `dist\`:

- `sni-drive.exe` (~12 MB) — the app + bundled, trimmed .NET runtime.
- `winfsp-msil.dll` (~177 KB) — the WinFsp managed binding, kept as a loose
  file (see the single-file note below). Ship both together.

Settings used (all gated on `_IsPublishing`, so `dotnet build`/`run` keep the
fast framework-dependent dev loop):

- `SelfContained` + `PublishSingleFile` — bundled exe.
- `PublishTrimmed` (`TrimMode=partial`) — trims the framework down (~156 MB →
  ~12 MB). The reflection-heavy assemblies (`winfsp-msil`, the gRPC stack,
  `Google.Protobuf`) are kept whole via `TrimmerRootAssembly`.
- `EnableCompressionInSingleFile` — compresses the bundle.
- `IncludeNativeLibrariesForSelfExtract`, `DebugType=none`.

The tray icon is baked into the exe via `<ApplicationIcon>` and extracted at
runtime, so it survives single-file publish without a loose `.ico`.

#### Two gotchas this build works around

- **WinFsp.Net + single-file:** its `CheckVersion()` reads its own
  `Assembly.Location`, which is **empty** inside a single-file bundle and throws
  `ArgumentException: The path is empty`. The fix is to exclude `winfsp-msil.dll`
  from the bundle (a publish target does this) so it stays a real file on disk —
  hence the two-file output.
- **WinFsp native DLL discovery:** WinFsp's `InstallDir` registry key often
  exists only in the 32-bit (`WOW6432Node`) view, which a 64-bit process can't
  see, so WinFsp.Net's own loader can fail. At startup the app finds WinFsp's
  `bin` (both registry views + standard paths + `WINFSP_INSTALL`) and pre-loads
  `winfsp-x64.dll` by full path.

#### Why not AOT?

Native AOT is **not** used. **WinFsp.Net** binds its native callbacks via
reflection/marshaling and the **gRPC/protobuf** client relies on reflection —
AOT cannot resolve these. Trimmed single-file already gets the size down to
~12 MB without that risk.

The build does **not** require WinFsp to be installed (the managed `WinFsp.Net`
binding is enough to compile); the WinFsp **runtime** is only needed to actually
mount at runtime.

## GitHub releases

GitHub Actions automates the same publish flow described above.

- Pushing a tag that matches `v*` (for example `v0.1.0`) builds the Windows x64
  publish output, packages `sni-drive.exe`, `winfsp-msil.dll`, `README.md`, and
  `LICENSE` into a zip, writes `SHA256SUMS.txt`, and attaches both files to a
  GitHub Release.
- Running the `Release` workflow manually from the Actions tab builds the same
  zip and checksum as a downloadable workflow artifact without creating a GitHub
  Release.
- Tags containing `-` (for example `v0.2.0-rc1`) are published as prereleases.

Typical release flow:

```
git tag v0.1.0
git push origin v0.1.0
```

## How it works

```
Explorer / any app
      │  (NTFS-like file ops)
      ▼
   WinFsp  ──►  SnesFileSystem (FileSystemBase)
                      │  gRPC (Grpc.Net.Client)
                      ▼
                    SNI  ──►  usb2snes / USB  ──►  sd2snes / FXPak
```

- **Device detection** — `DeviceWatcher` polls SNI's `Devices.ListDevices` every
  2 s and selects the first device advertising the `ReadDirectory` + `GetFile` +
  `PutFile` capabilities. Attach mounts the drive; detach (debounced over a few
  missed polls) unmounts it.
- **Reads** — SNI only does whole-file `GetFile`. Because Explorer reports a
  copy size from the file size it gets at open time (and SNI's `ReadDirectory`
  carries no size), opening a file fetches it fully so the true size can be
  reported and reads served from the buffer. To avoid re-fetching the whole file
  on each of the several opens Explorer issues per copy, fetched contents go into
  a **shared, path-keyed content cache** (30 s TTL, 256 MB LRU budget) that is
  invalidated on any write/delete/rename.
- **Writes (buffer-and-flush)** — writes mutate the in-memory buffer and mark it
  dirty. A single `PutFile` uploads the whole file when the handle is cleaned up
  or flushed. This matches SNI's whole-file write model and avoids re-uploading on
  every 64 KB write Explorer issues.
- **Control shortcuts** — appending `.boot` to a filename in a rename calls SNI's
  `BootFile` for the original path and then rejects the actual rename so the SD
  card name stays unchanged. Writing `/reset.sni` or `/menu.sni` creates a
  virtual, write-only command file that discards the data and calls
  `ResetSystem` or `ResetToMenu` once on flush/cleanup.
- **Directory listings** are cached for ~1 s to keep Explorer responsive over
  slow USB; the cache is invalidated on any mutation.

## Known limitations

These stem from what the SNI filesystem protocol exposes, not from `sni-drive`:

- **No timestamps.** SNI does not report file mtime/ctime, so files show the
  current time.
- **Opening a file fetches it whole.** Sizes aren't in directory listings, so the
  first open of a file pulls it over USB to learn the size (then cached). A large
  ROM copy therefore shows a "calculating…" pause for the initial fetch before the
  copy itself runs — this is normal, not a hang.
- **Whole-file writes.** Saving a large ROM re-uploads the entire file over USB —
  expected given the protocol; there is no partial/random write on the device.
  Overwriting an existing file skips fetching the old contents (it is truncated
  via the `Overwrite` path), so a test-edit-overwrite loop costs only the upload.
- **No "replace existing file?" prompt.** Because files report a 0 size until
  touched and a "now" timestamp, Explorer often does not see an overwrite as a
  real conflict and skips its confirmation dialog. The overwrite still happens
  correctly; there is just no prompt. Making it prompt would require fetching
  every file's size during directory listing, which would make browsing slow, so
  it is intentionally left off.
- **Rename within a folder only.** The FXPak's `mv` renames a file in place; it
  cannot move between folders. Cross-folder moves are reported to Windows as
  "not same device" so Explorer falls back to copy-then-delete.
- **Directory delete is recursive via Windows.** A directory can only be removed
  once empty (the FXPak always reports `.`/`..`, which are excluded from the
  emptiness check); Explorer deletes the contents first, then the folder. Creating
  a directory that already exists is treated as success (idempotent).
- **Nominal free space.** SNI does not report SD free/total space, so a fixed
  nominal capacity is advertised to Explorer.
- Single device at a time. If multiple filesystem-capable devices are present,
  the first one is used.

## Troubleshooting

- **`--selftest` says "no devices" but a device is connected.** Ensure SNI is
  actually running on the endpoint (default `localhost:8191`). Run with
  `--selftest`; it now surfaces the raw RPC error. An `Unimplemented: unknown
  service ...` error means a proto/service-name mismatch (the vendored
  `sni.proto` must have **no** `package` declaration, matching upstream).
- **`TypeInitializationException: incorrect dll version (need X, have Y)` at
  mount.** The `WinFsp.Net` NuGet package version must match your installed WinFsp
  runtime's major.minor — the binding refuses to load a mismatched native DLL.
  Check the installed version (`winfsp-x64.dll` properties under
  `C:\Program Files (x86)\WinFsp\bin`) and pin `WinFsp.Net` in
  `src/SniDrive/SniDrive.csproj` to the same major.minor.
- **Copying off the card produces a 0-byte file / stalls at 99%.** Fixed: this was
  a missing file size at open and per-handle (un-shared) read buffers causing
  repeated full re-fetches. Make sure you're running a current build.

## Project layout

```
sni-drive.sln
protos/sni.proto                 vendored subset of alttpo/sni (Devices + control/fs)
src/SniDrive/
  Program.cs                     entrypoint, CLI, selftest, lifecycle
  Config.cs                      argument parsing + defaults (tray by default)
  Log.cs                         console logger
  ConsoleHost.cs                 attach/alloc/show/hide the console (WinExe)
  MountManager.cs                attach→mount / detach→unmount wiring
  TrayHost.cs                    Win32 system-tray UI + menu (no WinForms)
  Sni/SniClient.cs               gRPC channel + Devices/control/filesystem calls
  Sni/DeviceWatcher.cs           polling + attach/detach events
  Fs/SnesFileSystem.cs           WinFsp FileSystemBase implementation
  Fs/FileNode.cs                 per-handle buffer (buffer-and-flush)
  Fs/DirCache.cs                 short-TTL directory listing cache
  Fs/ContentCache.cs             shared path-keyed whole-file content cache
```

## License

MIT. See `LICENSE`.
