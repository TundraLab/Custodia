using System.Text.Json;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Security;

namespace TundraDrive.Core.Remote;

public interface IRemoteDeviceStore
{
    Task<RemoteDevicesStoreState> GetOrInitializeAsync(CancellationToken cancellationToken = default);
    Task AddOrUpdateDeviceAsync(RemotePairedDeviceInfo device, CancellationToken cancellationToken = default);
    Task TouchDeviceLastSeenAsync(string deviceId, DateTimeOffset lastSeenUtc, CancellationToken cancellationToken = default);
    Task<bool> RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken = default);
    Task RemoveAllDevicesAsync(CancellationToken cancellationToken = default);
}

public sealed class JsonRemoteDeviceStore : IRemoteDeviceStore
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _filePath;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public JsonRemoteDeviceStore(string? storeFilePath = null)
    {
        _filePath = string.IsNullOrWhiteSpace(storeFilePath)
            ? AppPaths.RemoteDevicesFilePath
            : storeFilePath;
    }

    public async Task<RemoteDevicesStoreState> GetOrInitializeAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadOrCreateLockedAsync(cancellationToken);
            return CloneState(state);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task AddOrUpdateDeviceAsync(RemotePairedDeviceInfo device, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(device);
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadOrCreateLockedAsync(cancellationToken);
            state.Devices.RemoveAll(d => string.Equals(d.DeviceId, device.DeviceId, StringComparison.Ordinal));
            state.Devices.Add(device);
            await SaveLockedAsync(state, cancellationToken);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task TouchDeviceLastSeenAsync(string deviceId, DateTimeOffset lastSeenUtc, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadOrCreateLockedAsync(cancellationToken);
            var index = state.Devices.FindIndex(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal));
            if (index >= 0)
            {
                state.Devices[index] = state.Devices[index] with { LastSeenAtUtc = lastSeenUtc };
                await SaveLockedAsync(state, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<bool> RemoveDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadOrCreateLockedAsync(cancellationToken);
            var removed = state.Devices.RemoveAll(d => string.Equals(d.DeviceId, deviceId, StringComparison.Ordinal)) > 0;
            if (removed)
            {
                await SaveLockedAsync(state, cancellationToken);
            }

            return removed;
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RemoveAllDevicesAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken);
        try
        {
            var state = await LoadOrCreateLockedAsync(cancellationToken);
            if (state.Devices.Count > 0)
            {
                state.Devices.Clear();
                await SaveLockedAsync(state, cancellationToken);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task<RemoteDevicesStoreState> LoadOrCreateLockedAsync(CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            PosixPermissionHelper.EnsurePrivateDirectory(dir);
        }

        RemoteDevicesStoreState? state = null;
        if (File.Exists(_filePath))
        {
            try
            {
                await using var stream = File.OpenRead(_filePath);
                state = await JsonSerializer.DeserializeAsync<RemoteDevicesStoreState>(
                    stream,
                    SerializerOptions,
                    cancellationToken);
            }
            catch
            {
                state = null;
            }
        }

        var changed = state is null;
        state ??= new RemoteDevicesStoreState();
        state.Devices ??= [];

        if (string.IsNullOrWhiteSpace(state.HostId))
        {
            state.HostId = RemoteCrypto.GenerateRandomHex(16);
            changed = true;
        }

        if (string.IsNullOrWhiteSpace(state.HostAuthSecretBase64))
        {
            state.HostAuthSecretBase64 = RemoteCrypto.GenerateRandomTokenUrlSafe(32);
            changed = true;
        }

        if (changed)
        {
            await SaveLockedAsync(state, cancellationToken);
        }
        else
        {
            PosixPermissionHelper.EnsureFileMode0600(_filePath);
        }

        return state;
    }

    private async Task SaveLockedAsync(RemoteDevicesStoreState state, CancellationToken cancellationToken)
    {
        var dir = Path.GetDirectoryName(_filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            PosixPermissionHelper.EnsurePrivateDirectory(dir);
        }

        var tempPath = $"{_filePath}.{Guid.NewGuid():N}.tmp";
        await using (var stream = File.Create(tempPath))
        {
            await JsonSerializer.SerializeAsync(stream, state, SerializerOptions, cancellationToken);
        }

        PosixPermissionHelper.EnsureFileMode0600(tempPath);
        File.Move(tempPath, _filePath, overwrite: true);
        PosixPermissionHelper.EnsureFileMode0600(_filePath);
    }

    private static RemoteDevicesStoreState CloneState(RemoteDevicesStoreState source) =>
        new()
        {
            HostId = source.HostId,
            HostAuthSecretBase64 = source.HostAuthSecretBase64,
            Devices = [.. source.Devices]
        };
}
