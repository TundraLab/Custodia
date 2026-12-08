using Google.Apis.Auth.OAuth2.Responses;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Sync;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Localization;

namespace TundraDrive.Desktop.Services;

public sealed class FileManagerActionHandler
{
    private readonly IDriveSyncService _syncService;
    private readonly IGoogleDriveClient _driveClient;
    private readonly FileManagerStatusResolver _statusResolver;
    private readonly IDesktopNotificationService _notificationService;
    private readonly ILocalizationService _localization;
    private readonly ILogger<FileManagerActionHandler> _logger;
    private readonly IVirtualDriveService? _virtualDrive;

    public FileManagerActionHandler(
        IDriveSyncService syncService,
        IGoogleDriveClient driveClient,
        FileManagerStatusResolver statusResolver,
        IDesktopNotificationService notificationService,
        ILocalizationService localization,
        ILogger<FileManagerActionHandler> logger,
        IVirtualDriveService? virtualDrive = null)
    {
        _syncService = syncService;
        _driveClient = driveClient;
        _statusResolver = statusResolver;
        _notificationService = notificationService;
        _localization = localization;
        _logger = logger;
        _virtualDrive = virtualDrive;
    }

    public Func<Uri, Task>? OpenExternalUriCallback { get; set; }
    public Func<string, Task>? CopyTextCallback { get; set; }
    public Action<int?>? ShowWindowCallback { get; set; }
    public Action<string?>? FocusPathInAppCallback { get; set; }
    public Action? OpenAccountSettingsCallback { get; set; }

    public async Task<FileManagerActionResult> ExecuteAsync(
        FileManagerActionRequest request,
        CancellationToken cancellationToken = default)
    {
        if (request is null || string.IsNullOrWhiteSpace(request.Action))
        {
            return new FileManagerActionResult(false, Error: "missing_action");
        }

        var action = request.Action.Trim().ToLowerInvariant();
        var paths = (request.Paths ?? [])
            .Select(FileManagerStatusResolver.NormalizeLocalPath)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        try
        {
            return action switch
            {
                "sync" => await HandleSyncAsync(paths, cancellationToken),
                "open_drive" => await HandleOpenDriveAsync(paths, cancellationToken),
                "copy_link" => await HandleCopyLinkAsync(paths, cancellationToken),
                "toggle_pause" => await HandleTogglePauseAsync(paths, cancellationToken),
                "add_folder" => await HandleAddFolderAsync(paths, cancellationToken),
                "upload" => await HandleUploadAsync(paths, cancellationToken),
                "show_in_app" => await HandleShowInAppAsync(paths, cancellationToken),
                _ => new FileManagerActionResult(false, Error: $"unsupported_action:{action}")
            };
        }
        catch (OperationCanceledException)
        {
            return new FileManagerActionResult(false, Error: "cancelled");
        }
        catch (TokenResponseException ex)
        {
            _logger.LogWarning(ex, "File manager action {Action} failed due to expired OAuth token.", action);
            return await HandleSessionExpiredAsync();
        }
        catch (Google.GoogleApiException ex) when (ex.HttpStatusCode == System.Net.HttpStatusCode.Unauthorized)
        {
            _logger.LogWarning(ex, "File manager action {Action} failed with 401 unauthorized.", action);
            return await HandleSessionExpiredAsync();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "File manager action {Action} failed.", action);
            var message = _localization.Format("ShellNotifyActionErrorFmt", ex.Message);
            await NotifyAsync(message, NotificationUrgency.Critical);
            return new FileManagerActionResult(false, Error: ex.Message);
        }
    }

    private async Task<FileManagerActionResult> HandleSyncAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        if (!IsConnected())
        {
            return await HandleNotConnectedAsync();
        }

        if (paths.Length == 0)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await _syncService.TriggerSyncAllAsync();
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Background sync all triggered by shell failed.");
                }
            }, CancellationToken.None);

            var allMsg = _localization.Format("ShellNotifySyncStartedFmt", _localization.Text("NavSyncFolders"));
            return new FileManagerActionResult(true, Message: allMsg);
        }

        var vfsPaths = paths.Where(IsPathInsideVirtualDrive).ToArray();
        if (vfsPaths.Length > 0 && _virtualDrive is not null)
        {
            foreach (var vfsPath in vfsPaths)
            {
                _virtualDrive.InvalidatePathCache(vfsPath);
            }

            if (_syncService.IsOnline && IsConnected())
            {
                _ = Task.Run(async () =>
                {
                    try
                    {
                        await _syncService.TriggerSyncAllAsync();
                    }
                    catch (Exception ex)
                    {
                        _logger.LogWarning(ex, "Background sync all from virtual drive shell action failed.");
                    }
                }, CancellationToken.None);
            }

            var vfsMsg = _localization.Text("VirtualDriveRefreshedNotify");
            await NotifyAsync(vfsMsg, NotificationUrgency.Normal, vfsPaths[0]);
            if (vfsPaths.Length == paths.Length)
            {
                return new FileManagerActionResult(true, Message: vfsMsg);
            }
        }

        var folders = await CollectOwningFoldersAsync(paths, cancellationToken);
        if (folders.Count == 0)
        {
            var notSyncedMsg = _localization.Text("ShellNotifyNotSyncedYet");
            await NotifyAsync(notSyncedMsg, NotificationUrgency.Low);
            return new FileManagerActionResult(false, Error: "not_synced", Message: notSyncedMsg);
        }

        foreach (var folder in folders)
        {
            var folderId = folder.Id;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _syncService.TriggerFolderSyncAsync(folderId);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Background folder sync triggered by shell failed for {FolderId}.", folderId);
                }
            }, CancellationToken.None);
        }

        var names = string.Join(", ", folders.Select(f => f.EffectiveDisplayName));
        var msg = _localization.Format("ShellNotifySyncStartedFmt", names);
        await NotifyAsync(msg, NotificationUrgency.Normal, folders[0].LocalPath);
        return new FileManagerActionResult(true, Message: msg);
    }

    private async Task<FileManagerActionResult> HandleOpenDriveAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        var target = paths.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(target))
        {
            var msg = _localization.Text("ShellNotifyNotSyncedYet");
            await NotifyAsync(msg, NotificationUrgency.Low);
            return new FileManagerActionResult(false, Error: "missing_path", Message: msg);
        }

        var status = await _statusResolver.ResolveStatusAsync(target, cancellationToken);
        var driveUrl = status.DriveUrl;
        if (string.IsNullOrWhiteSpace(driveUrl))
        {
            var owning = await _statusResolver.FindOwningFolderAsync(target, cancellationToken);
            if (owning is not null)
            {
                driveUrl = FileManagerStatusResolver.BuildDriveUrl(owning.RemoteFolderId, isFolder: true);
            }
        }

        if (string.IsNullOrWhiteSpace(driveUrl))
        {
            var msg = _localization.Text("ShellNotifyNotSyncedYet");
            await NotifyAsync(msg, NotificationUrgency.Low, target);
            return new FileManagerActionResult(false, Error: "not_synced", Message: msg);
        }

        if (OpenExternalUriCallback is not null)
        {
            await OpenExternalUriCallback.Invoke(new Uri(driveUrl));
        }

        return new FileManagerActionResult(true, Url: driveUrl);
    }

    private async Task<FileManagerActionResult> HandleCopyLinkAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        var target = paths.FirstOrDefault();
        if (string.IsNullOrWhiteSpace(target))
        {
            var msg = _localization.Text("ShellNotifyNotSyncedYet");
            await NotifyAsync(msg, NotificationUrgency.Low);
            return new FileManagerActionResult(false, Error: "missing_path", Message: msg);
        }

        var status = await _statusResolver.ResolveStatusAsync(target, cancellationToken);
        if (string.IsNullOrWhiteSpace(status.RemoteId) || string.IsNullOrWhiteSpace(status.DriveUrl))
        {
            var msg = _localization.Text("ShellNotifyNotSyncedYet");
            await NotifyAsync(msg, NotificationUrgency.Low, target);
            return new FileManagerActionResult(false, Error: "not_synced", Message: msg);
        }

        var itemName = Path.GetFileName(target);
        if (string.IsNullOrWhiteSpace(itemName))
        {
            itemName = status.FolderName ?? "Google Drive";
        }

        var shareUrl = status.DriveUrl;
        if (IsConnected() &&
            !string.Equals(status.RemoteId, "root", StringComparison.Ordinal) &&
            !string.Equals(status.RemoteId, "virtual-root", StringComparison.Ordinal) &&
            !string.Equals(status.RemoteId, "shared-with-me", StringComparison.Ordinal))
        {
            try
            {
                var enabledLink = await _syncService.EnableAnyoneLinkAsync(
                    status.RemoteId,
                    itemName,
                    canEdit: false,
                    cancellationToken);
                if (!string.IsNullOrWhiteSpace(enabledLink))
                {
                    shareUrl = enabledLink;
                }
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Falling back to direct Drive URL after share permission update failed.");
            }
        }

        if (CopyTextCallback is not null)
        {
            await CopyTextCallback.Invoke(shareUrl);
        }

        var copiedMsg = _localization.Format("ShellNotifyLinkCopiedFmt", itemName);
        await NotifyAsync(copiedMsg);
        return new FileManagerActionResult(true, Message: copiedMsg, Url: shareUrl);
    }

    private async Task<FileManagerActionResult> HandleTogglePauseAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        var folders = await CollectOwningFoldersAsync(paths, cancellationToken);
        if (folders.Count == 0)
        {
            var msg = _localization.Text("ShellNotifyNotSyncedYet");
            await NotifyAsync(msg, NotificationUrgency.Low);
            return new FileManagerActionResult(false, Error: "not_synced", Message: msg);
        }

        var shouldPause = !folders.All(f => f.IsPaused);
        foreach (var folder in folders)
        {
            await _syncService.SetFolderPausedAsync(folder.Id, shouldPause, cancellationToken);
        }

        _statusResolver.InvalidateCache();
        var names = string.Join(", ", folders.Select(f => f.EffectiveDisplayName));
        var notifyMsg = _localization.Format(
            shouldPause ? "ShellNotifyFolderPausedFmt" : "ShellNotifyFolderResumedFmt",
            names);
        await NotifyAsync(notifyMsg, NotificationUrgency.Normal, folders[0].LocalPath);
        return new FileManagerActionResult(true, Message: notifyMsg);
    }

    private async Task<FileManagerActionResult> HandleAddFolderAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        if (!IsConnected())
        {
            return await HandleNotConnectedAsync();
        }

        var added = new List<LocalSyncFolder>();
        LocalSyncFolder? alreadySynced = null;
        foreach (var dirPath in paths)
        {
            if (!Directory.Exists(dirPath) || IsPathInsideVirtualDrive(dirPath))
            {
                continue;
            }

            var owning = await _statusResolver.FindOwningFolderAsync(dirPath, cancellationToken);
            if (owning is not null)
            {
                alreadySynced ??= owning;
                continue;
            }

            var folderName = new DirectoryInfo(dirPath).Name;
            var remoteFolder = await _driveClient.FindOrCreateFolderAsync(folderName, "root", cancellationToken);
            if (remoteFolder is null || string.IsNullOrWhiteSpace(remoteFolder.Id))
            {
                continue;
            }

            var remoteName = string.IsNullOrWhiteSpace(remoteFolder.Name)
                ? folderName
                : $"{_localization.Text("MyDriveLabel")}/{remoteFolder.Name}";

            var created = await _syncService.AddSyncFolderAsync(
                dirPath,
                remoteFolder.Id,
                remoteName,
                SyncMode.TwoWay,
                cancellationToken);
            added.Add(created);
        }

        if (added.Count == 0)
        {
            if (alreadySynced is not null)
            {
                var alreadyMsg = _localization.Format("ShellNotifyFolderAlreadySyncedFmt", alreadySynced.EffectiveDisplayName);
                await NotifyAsync(alreadyMsg, NotificationUrgency.Normal, alreadySynced.LocalPath);
                return new FileManagerActionResult(true, Message: alreadyMsg);
            }

            var fallbackMsg = _localization.Text("ShellNotifyNotSyncedYet");
            await NotifyAsync(fallbackMsg, NotificationUrgency.Low);
            return new FileManagerActionResult(false, Error: "no_eligible_folders", Message: fallbackMsg);
        }

        _statusResolver.InvalidateCache();
        var names = string.Join(", ", added.Select(f => f.EffectiveDisplayName));
        var msg = _localization.Format("ShellNotifyFolderAddedFmt", names);
        await NotifyAsync(msg, NotificationUrgency.Normal, added[0].LocalPath);
        return new FileManagerActionResult(true, Message: msg);
    }

    private async Task<FileManagerActionResult> HandleUploadAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        if (!IsConnected())
        {
            return await HandleNotConnectedAsync();
        }

        var uploadedNames = new List<string>();
        foreach (var filePath in paths)
        {
            if (!File.Exists(filePath))
            {
                continue;
            }

            await _syncService.UploadSingleFileAsync(filePath, "root", cancellationToken);
            uploadedNames.Add(Path.GetFileName(filePath));
        }

        if (uploadedNames.Count == 0)
        {
            return new FileManagerActionResult(false, Error: "no_files");
        }

        var summary = uploadedNames.Count == 1
            ? uploadedNames[0]
            : $"{uploadedNames.Count}";
        var msg = _localization.Format("ShellNotifyUploadDoneFmt", summary);
        await NotifyAsync(msg, NotificationUrgency.Normal, paths[0]);
        return new FileManagerActionResult(true, Message: msg);
    }

    private async Task<FileManagerActionResult> HandleShowInAppAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        var targetTab = 1;
        var first = paths.FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(first))
        {
            var status = await _statusResolver.ResolveStatusAsync(first, cancellationToken);
            if (!status.IsFolder || IsPathInsideVirtualDrive(first))
            {
                targetTab = 0;
            }
        }

        FocusPathInAppCallback?.Invoke(first);
        ShowWindowCallback?.Invoke(targetTab);
        return new FileManagerActionResult(true);
    }

    private async Task<List<LocalSyncFolder>> CollectOwningFoldersAsync(
        string[] paths,
        CancellationToken cancellationToken)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var folders = new List<LocalSyncFolder>();

        foreach (var path in paths)
        {
            var owning = await _statusResolver.FindOwningFolderAsync(path, cancellationToken);
            if (owning is not null && seen.Add(owning.Id))
            {
                folders.Add(owning);
            }
        }

        return folders;
    }

    private bool IsPathInsideVirtualDrive(string path)
    {
        if (_virtualDrive is null || string.IsNullOrWhiteSpace(_virtualDrive.MountPath))
        {
            return false;
        }

        if (_virtualDrive.TryResolvePath(path, out _))
        {
            return true;
        }

        if (!_virtualDrive.IsMounted)
        {
            return false;
        }

        var normalizedMount = FileManagerStatusResolver.NormalizeLocalPath(_virtualDrive.MountPath);
        var normalizedTarget = FileManagerStatusResolver.NormalizeLocalPath(path);
        if (string.IsNullOrWhiteSpace(normalizedMount) || string.IsNullOrWhiteSpace(normalizedTarget))
        {
            return false;
        }

        if (string.Equals(normalizedTarget, normalizedMount, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = normalizedMount == "/" ? "/" : normalizedMount + Path.DirectorySeparatorChar;
        return normalizedTarget.StartsWith(prefix, StringComparison.Ordinal);
    }

    private bool IsConnected() =>
        _driveClient.IsConnected || _syncService.CurrentAccount.IsConnected;

    private async Task<FileManagerActionResult> HandleNotConnectedAsync()
    {
        if (OpenAccountSettingsCallback is not null)
        {
            OpenAccountSettingsCallback.Invoke();
        }
        else
        {
            ShowWindowCallback?.Invoke(4);
        }

        var msg = _localization.Text("ShellNotifyConnectFirst");
        await NotifyAsync(msg, NotificationUrgency.Normal);
        return new FileManagerActionResult(false, Error: "not_connected", Message: msg);
    }

    private async Task<FileManagerActionResult> HandleSessionExpiredAsync()
    {
        if (OpenAccountSettingsCallback is not null)
        {
            OpenAccountSettingsCallback.Invoke();
        }
        else
        {
            ShowWindowCallback?.Invoke(4);
        }

        var msg = _localization.Text("ShellNotifySessionExpired");
        await NotifyAsync(msg, NotificationUrgency.Critical);
        return new FileManagerActionResult(false, Error: "session_expired", Message: msg);
    }

    private Task NotifyAsync(
        string body,
        NotificationUrgency urgency = NotificationUrgency.Normal,
        string? targetPath = null) =>
        _notificationService.NotifyAsync(
            "Custódia",
            body,
            urgency,
            bypassThrottle: true,
            targetPath: targetPath);
}
