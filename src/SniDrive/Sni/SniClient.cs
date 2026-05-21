using Grpc.Core;
using Grpc.Net.Client;
using Google.Protobuf;
using SNI;

namespace SniDrive.Sni;

/// <summary>
/// Thin wrapper around the SNI gRPC channel exposing the Devices and
/// DeviceFilesystem/DeviceControl operations sni-drive needs. All device calls
/// target a single device URI bound by the caller.
/// </summary>
public sealed class SniClient : IDisposable
{
    private readonly GrpcChannel _channel;
    private readonly Devices.DevicesClient _devices;
    private readonly DeviceControl.DeviceControlClient _control;
    private readonly DeviceFilesystem.DeviceFilesystemClient _fs;

    public SniClient(string endpoint)
    {
        _channel = GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            // ROM transfers can be a few MB; lift the default 4MB receive cap.
            MaxReceiveMessageSize = 64 * 1024 * 1024,
            MaxSendMessageSize = 64 * 1024 * 1024,
        });
        _devices = new Devices.DevicesClient(_channel);
        _control = new DeviceControl.DeviceControlClient(_channel);
        _fs = new DeviceFilesystem.DeviceFilesystemClient(_channel);
    }

    /// <summary>
    /// List devices that expose the filesystem capabilities we need to act as a
    /// drive. Returns an empty list if SNI is unreachable.
    /// </summary>
    public async Task<IReadOnlyList<DevicesResponse.Types.Device>> ListFilesystemDevicesAsync(
        CancellationToken ct = default)
    {
        DevicesResponse resp;
        try
        {
            resp = await _devices.ListDevicesAsync(new DevicesRequest(), cancellationToken: ct);
        }
        catch (RpcException)
        {
            return Array.Empty<DevicesResponse.Types.Device>();
        }

        return resp.Devices.Where(IsUsable).ToList();
    }

    /// <summary>
    /// Raw, unfiltered device list. Throws on RPC error so callers (selftest)
    /// can see what actually happened.
    /// </summary>
    public async Task<IReadOnlyList<DevicesResponse.Types.Device>> ListAllDevicesAsync(
        CancellationToken ct = default)
    {
        var resp = await _devices.ListDevicesAsync(new DevicesRequest(), cancellationToken: ct);
        return resp.Devices;
    }

    /// <summary>A device is usable as a drive only if it supports the core file ops.</summary>
    private static bool IsUsable(DevicesResponse.Types.Device d)
    {
        var caps = d.Capabilities;
        return caps.Contains(DeviceCapability.ReadDirectory)
            && caps.Contains(DeviceCapability.GetFile)
            && caps.Contains(DeviceCapability.PutFile);
    }

    // --- Filesystem operations, bound to a device URI -----------------------

    public async Task<IReadOnlyList<DirEntry>> ReadDirectoryAsync(string uri, string path, CancellationToken ct = default)
    {
        var resp = await _fs.ReadDirectoryAsync(new ReadDirectoryRequest { Uri = uri, Path = path }, cancellationToken: ct);
        return resp.Entries;
    }

    public async Task<byte[]> GetFileAsync(string uri, string path, CancellationToken ct = default)
    {
        var resp = await _fs.GetFileAsync(new GetFileRequest { Uri = uri, Path = path }, cancellationToken: ct);
        return resp.Data.ToByteArray();
    }

    public Task PutFileAsync(string uri, string path, byte[] data, CancellationToken ct = default)
        => _fs.PutFileAsync(new PutFileRequest { Uri = uri, Path = path, Data = ByteString.CopyFrom(data) },
            cancellationToken: ct).ResponseAsync;

    public Task MakeDirectoryAsync(string uri, string path, CancellationToken ct = default)
        => _fs.MakeDirectoryAsync(new MakeDirectoryRequest { Uri = uri, Path = path }, cancellationToken: ct).ResponseAsync;

    public Task RemoveFileAsync(string uri, string path, CancellationToken ct = default)
        => _fs.RemoveFileAsync(new RemoveFileRequest { Uri = uri, Path = path }, cancellationToken: ct).ResponseAsync;

    public Task RenameFileAsync(string uri, string path, string newPath, CancellationToken ct = default)
        => _fs.RenameFileAsync(new RenameFileRequest { Uri = uri, Path = path, NewFilename = newPath }, cancellationToken: ct).ResponseAsync;

    public Task BootFileAsync(string uri, string path, CancellationToken ct = default)
        => _fs.BootFileAsync(new BootFileRequest { Uri = uri, Path = path }, cancellationToken: ct).ResponseAsync;

    // --- Device control operations, bound to a device URI -------------------

    public Task ResetSystemAsync(string uri, CancellationToken ct = default)
        => _control.ResetSystemAsync(new ResetSystemRequest { Uri = uri }, cancellationToken: ct).ResponseAsync;

    public Task ResetToMenuAsync(string uri, CancellationToken ct = default)
        => _control.ResetToMenuAsync(new ResetToMenuRequest { Uri = uri }, cancellationToken: ct).ResponseAsync;

    public void Dispose() => _channel.Dispose();
}
