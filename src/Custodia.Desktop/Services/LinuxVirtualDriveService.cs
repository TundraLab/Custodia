using Microsoft.Extensions.Logging;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Sync;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Localization;

namespace TundraDrive.Desktop.Services;

public sealed class LinuxVirtualDriveService : IVirtualDriveService, IDisposable
{
    private readonly IGoogleDriveClient _driveClient;
    private readonly IDriveSyncService _syncService;
    private readonly IAppSettingsService _settingsService;
    private readonly ILocalizationService _localization;
    private readonly ILogger<LinuxVirtualDriveService> _logger;
    private readonly SemaphoreSlim _mountGate = new(1, 1);

    private FuseSession? _session;
    private GoogleDriveVirtualFileSystem? _vfs;
    private string? _mountedAccountKey;
    private int _disposed;

    public LinuxVirtualDriveService(
        IGoogleDriveClient driveClient,
        IDriveSyncService syncService,
        IAppSettingsService settingsService,
        ILocalizationService localization,
        ILogger<LinuxVirtualDriveService> logger)
    {
        _driveClient = driveClient;
        _syncService = syncService;
        _settingsService = settingsService;
        _localization = localization;
        _logger = logger;

        MountPath = ResolveMountPath(settingsService.Current.VirtualDriveMountPath);
        IsFuseAvailable = FuseMountHelper.IsFuseAvailable();

        _syncService.AccountChanged += OnAccountChanged;
        _settingsService.SettingsChanged += OnSettingsChanged;
        _localization.LanguageChanged += OnLanguageChanged;
    }

    public bool IsMounted => State == VirtualDriveMountState.Mounted && _session is not null;
    public bool IsFuseAvailable { get; private set; }
    public VirtualDriveMountState State { get; private set; } = VirtualDriveMountState.Unmounted;
    public string MountPath { get; private set; }
    public string? LastError { get; private set; }

    public event EventHandler? StateChanged;

    public async Task StartOrRefreshAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _mountGate.WaitAsync(cancellationToken);
        try
        {
            var settings = _settingsService.Current;
            var targetMountPath = ResolveMountPath(settings.VirtualDriveMountPath);
            MountPath = targetMountPath;
            IsFuseAvailable = FuseMountHelper.IsFuseAvailable();

            if (!OperatingSystem.IsLinux() || !IsFuseAvailable)
            {
                await UnmountInternalAsync();
                State = VirtualDriveMountState.FuseUnavailable;
                LastError = "fusermount3 or /dev/fuse is not available.";
                RaiseStateChanged();
                return;
            }

            if (!settings.VirtualDriveEnabled)
            {
                await UnmountInternalAsync();
                State = VirtualDriveMountState.Unmounted;
                LastError = null;
                RaiseStateChanged();
                return;
            }

            if (!_driveClient.IsConnected && !_syncService.CurrentAccount.IsConnected)
            {
                await UnmountInternalAsync();
                State = VirtualDriveMountState.WaitingForAccount;
                LastError = null;
                RaiseStateChanged();
                return;
            }

            var accountKey = !string.IsNullOrWhiteSpace(_syncService.CurrentAccount.Id)
                ? _syncService.CurrentAccount.Id
                : _driveClient.ActiveAccountKey;

            if (_session is not null &&
                _vfs is not null &&
                string.Equals(MountPath, targetMountPath, StringComparison.Ordinal) &&
                string.Equals(_mountedAccountKey, accountKey, StringComparison.Ordinal) &&
                FuseMountHelper.IsMountedAt(targetMountPath))
            {
                _vfs.SetLanguage(_localization.IsEnglish);
                _vfs.InvalidateCache();
                State = VirtualDriveMountState.Mounted;
                LastError = null;
                RaiseStateChanged();
                return;
            }

            await UnmountInternalAsync();

            if (FuseMountHelper.IsMountedAt(targetMountPath))
            {
                FuseMountHelper.TryUnmount(targetMountPath, lazyFallback: true);
            }

            if (Directory.Exists(targetMountPath))
            {
                try
                {
                    if (Directory.EnumerateFileSystemEntries(targetMountPath).Any())
                    {
                        State = VirtualDriveMountState.Error;
                        LastError = $"Directory '{targetMountPath}' is not empty.";
                        RaiseStateChanged();
                        return;
                    }
                }
                catch (Exception ex)
                {
                    State = VirtualDriveMountState.Error;
                    LastError = ex.Message;
                    RaiseStateChanged();
                    return;
                }
            }
            else
            {
                Directory.CreateDirectory(targetMountPath);
            }

            State = VirtualDriveMountState.Mounting;
            LastError = null;
            RaiseStateChanged();

            ApplyGnomeFolderIconAndEmblem(targetMountPath);

            var vfs = new GoogleDriveVirtualFileSystem(
                _driveClient,
                _syncService,
                AppPaths.VirtualDriveCacheDirectory,
                AppPaths.VirtualDriveStagingDirectory,
                _localization.IsEnglish,
                _logger);

            var fuseFd = FuseMountHelper.MountAndReceiveFuseFd(targetMountPath, out var mountError);
            if (fuseFd < 0)
            {
                vfs.Dispose();
                State = VirtualDriveMountState.Error;
                LastError = mountError ?? "Failed to mount virtual drive.";
                _logger.LogWarning("Virtual drive mount failed at '{MountPath}': {Error}", targetMountPath, LastError);
                RaiseStateChanged();
                return;
            }

            var session = new FuseSession(fuseFd, targetMountPath, vfs, _logger);
            session.Start();
            _ = session.WaitForInit(TimeSpan.FromSeconds(5));

            _vfs = vfs;
            _session = session;
            _mountedAccountKey = accountKey;
            State = VirtualDriveMountState.Mounted;
            LastError = null;

            _ = Task.Run(() => ApplyGnomeFolderIconAndEmblem(targetMountPath), CancellationToken.None);
            _logger.LogInformation("Mounted virtual Google Drive at '{MountPath}'.", targetMountPath);
            RaiseStateChanged();
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Unexpected failure mounting virtual drive.");
            State = VirtualDriveMountState.Error;
            LastError = ex.Message;
            RaiseStateChanged();
        }
        finally
        {
            _mountGate.Release();
        }
    }

    public async Task UnmountAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _mountGate.WaitAsync(cancellationToken);
        try
        {
            await UnmountInternalAsync();
            State = VirtualDriveMountState.Unmounted;
            LastError = null;
            RaiseStateChanged();
        }
        finally
        {
            _mountGate.Release();
        }
    }

    public bool TryResolvePath(string localPath, out VirtualDriveResolvedItem? item)
    {
        item = null;
        var vfs = _vfs;
        if (vfs is null || State != VirtualDriveMountState.Mounted)
        {
            return false;
        }

        return vfs.TryResolvePath(MountPath, localPath, out item);
    }

    public void InvalidatePathCache(string? localPath = null)
    {
        _vfs?.InvalidateCache(localPath, MountPath);
    }

    internal static void ApplyGnomeFolderIconAndEmblem(string mountPath)
    {
        if (!OperatingSystem.IsLinux() || string.IsNullOrWhiteSpace(mountPath) || !Directory.Exists(mountPath))
        {
            return;
        }

        try
        {
            string? iconPath = null;
            if (File.Exists(LinuxDesktopIntegrationHelper.InstalledPngIconPath))
            {
                iconPath = LinuxDesktopIntegrationHelper.InstalledPngIconPath;
            }
            else if (File.Exists("/usr/share/icons/hicolor/scalable/apps/custodia.svg"))
            {
                iconPath = "/usr/share/icons/hicolor/scalable/apps/custodia.svg";
            }
            else if (File.Exists("/usr/share/icons/hicolor/256x256/apps/custodia.png"))
            {
                iconPath = "/usr/share/icons/hicolor/256x256/apps/custodia.png";
            }

            if (!string.IsNullOrWhiteSpace(iconPath))
            {
                var iconUri = new Uri(iconPath).AbsoluteUri;
                LinuxDesktopIntegrationHelper.TryRunTool("gio", "set", "-t", "string", mountPath, "metadata::custom-icon", iconUri);
            }

            LinuxDesktopIntegrationHelper.TryRunTool("gio", "set", "-t", "stringv", mountPath, "metadata::emblems", FileManagerEmblems.EmblemSynced);
        }
        catch
        {
        }
    }

    private Task UnmountInternalAsync()
    {
        var session = Interlocked.Exchange(ref _session, null);
        var vfs = Interlocked.Exchange(ref _vfs, null);
        _mountedAccountKey = null;

        if (session is not null)
        {
            try
            {
                session.Dispose();
            }
            catch
            {
            }
        }
        else if (!string.IsNullOrWhiteSpace(MountPath) && FuseMountHelper.IsMountedAt(MountPath))
        {
            FuseMountHelper.TryUnmount(MountPath, lazyFallback: true);
        }

        if (vfs is not null)
        {
            try
            {
                vfs.Dispose();
            }
            catch
            {
            }
        }

        return Task.CompletedTask;
    }

    private static string ResolveMountPath(string? configured)
    {
        var raw = string.IsNullOrWhiteSpace(configured)
            ? AppPaths.DefaultVirtualDrivePath
            : configured;
        return FileManagerStatusResolver.NormalizeLocalPath(raw);
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);

    private void OnAccountChanged(object? sender, DriveAccount account)
    {
        _ = StartOrRefreshAsync();
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        _ = StartOrRefreshAsync();
    }

    private void OnLanguageChanged(object? sender, string language)
    {
        _vfs?.SetLanguage(_localization.IsEnglish);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _syncService.AccountChanged -= OnAccountChanged;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _localization.LanguageChanged -= OnLanguageChanged;

        try
        {
            _mountGate.Wait(2000);
            try
            {
                UnmountInternalAsync().GetAwaiter().GetResult();
            }
            finally
            {
                _mountGate.Release();
            }
        }
        catch
        {
            if (!string.IsNullOrWhiteSpace(MountPath) && FuseMountHelper.IsMountedAt(MountPath))
            {
                FuseMountHelper.TryUnmount(MountPath, lazyFallback: true);
            }
        }

        _mountGate.Dispose();
    }
}
