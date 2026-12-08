namespace TundraDrive.Core.VirtualDrive;

public sealed record VirtualDriveResolvedItem(
    string RemoteId,
    string Name,
    bool IsFolder,
    bool IsReadOnly,
    bool IsVirtualRoot,
    bool IsSyncing,
    string? DriveUrl);

public enum VirtualDriveMountState
{
    Unmounted = 0,
    Mounting = 1,
    Mounted = 2,
    WaitingForAccount = 3,
    FuseUnavailable = 4,
    Error = 5
}

public interface IVirtualDriveService
{
    bool IsMounted { get; }
    bool IsFuseAvailable { get; }
    VirtualDriveMountState State { get; }
    string MountPath { get; }
    string? LastError { get; }

    event EventHandler? StateChanged;

    Task StartOrRefreshAsync(CancellationToken cancellationToken = default);
    Task UnmountAsync(CancellationToken cancellationToken = default);
    bool TryResolvePath(string localPath, out VirtualDriveResolvedItem? item);
    void InvalidatePathCache(string? localPath = null);
}
