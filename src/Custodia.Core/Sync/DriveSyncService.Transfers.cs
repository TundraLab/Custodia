using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Security;

namespace TundraDrive.Core.Sync;

public sealed partial class DriveSyncService
{
    public Task<RemoteDriveNode> UploadSingleFileAsync(
        string localFilePath,
        string remoteFolderId = "root",
        CancellationToken cancellationToken = default) =>
        UploadSingleFileCoreAsync(localFilePath, remoteFolderId, existingRemoteFileId: null, existingQueueItem: null, cancellationToken);

    private async Task<RemoteDriveNode> UploadSingleFileCoreAsync(
        string localFilePath,
        string remoteFolderId,
        string? existingRemoteFileId,
        TransferQueueItem? existingQueueItem,
        CancellationToken cancellationToken)
    {
        if (!_driveClient.IsConnected)
        {
            throw new InvalidOperationException("Conta Google Drive não conectada.");
        }

        var fullPath = Path.GetFullPath(localFilePath);
        if (!File.Exists(fullPath))
        {
            throw new FileNotFoundException("Arquivo local não encontrado.", fullPath);
        }

        var fileInfo = new FileInfo(fullPath);
        var normalizedParent = string.IsNullOrWhiteSpace(remoteFolderId) ? "root" : remoteFolderId;
        var queueItem = existingQueueItem ?? CreateTransferItem(
            syncFolderId: "api-upload",
            fileName: fileInfo.Name,
            relativePath: fileInfo.Name,
            localPath: fullPath,
            remoteFileId: existingRemoteFileId,
            direction: TransferDirection.Upload,
            totalBytes: fileInfo.Length);
        queueItem.RemoteParentId = normalizedParent;
        queueItem.TotalBytes = fileInfo.Length;
        queueItem.ErrorMessage = null;
        queueItem.CompletedAtUtc = null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _transferCancellations[queueItem.Id] = linkedCts;

        try
        {
            queueItem.Status = TransferStatus.InProgress;
            PublishTransfer(queueItem);

            var uploaded = await UploadFileWithResumeAsync(
                syncFolderId: queueItem.SyncFolderId,
                fileInfo: fileInfo,
                parentFolderId: normalizedParent,
                existingRemoteFileId: existingRemoteFileId,
                queueItem: queueItem,
                cancellationToken: linkedCts.Token);

            queueItem.RemoteFileId = uploaded.Id;
            queueItem.TransferredBytes = queueItem.TotalBytes;
            queueItem.Status = TransferStatus.Completed;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);

            await LogAsync(ActivitySeverity.Success, "ApiUpload",
                $"Arquivo enviado: {fileInfo.Name}.",
                null, fullPath, cancellationToken);

            return uploaded;
        }
        catch (OperationCanceledException)
        {
            queueItem.Status = TransferStatus.Cancelled;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);
            throw;
        }
        catch (Exception ex)
        {
            queueItem.Status = TransferStatus.Failed;
            queueItem.ErrorMessage = ex.Message;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);
            await LogAsync(ActivitySeverity.Error, "ApiUploadFailed",
                $"Falha no envio ({fileInfo.Name}): {ex.Message}",
                null, fullPath, CancellationToken.None);
            throw;
        }
        finally
        {
            _transferCancellations.TryRemove(queueItem.Id, out _);
        }
    }

    public async Task TrashRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default)
    {
        var queueItem = CreateTransferItem("remote-trash", itemName, itemName, itemName, remoteFileId, TransferDirection.Delete, 0);
        queueItem.Status = TransferStatus.InProgress;
        PublishTransfer(queueItem);

        try
        {
            await _driveClient.TrashFileAsync(remoteFileId, cancellationToken);
            queueItem.Status = TransferStatus.Completed;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);

            await LogAsync(ActivitySeverity.Warning, "RemoteTrashed",
                $"Movido para a Lixeira do Google Drive ({itemName}).",
                null, itemName, cancellationToken);
        }
        catch (Exception ex)
        {
            queueItem.Status = TransferStatus.Failed;
            queueItem.ErrorMessage = ex.Message;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);
            throw;
        }
    }

    public async Task RestoreRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default)
    {
        await _driveClient.RestoreFileAsync(remoteFileId, cancellationToken);
        await LogAsync(ActivitySeverity.Success, "RemoteRestored",
            $"Item restaurado da Lixeira do Google Drive ({itemName}).",
            null, itemName, cancellationToken);
    }

    public async Task DeleteRemoteItemPermanentlyAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default)
    {
        var queueItem = CreateTransferItem("remote-delete", itemName, itemName, itemName, remoteFileId, TransferDirection.Delete, 0);
        queueItem.Status = TransferStatus.InProgress;
        PublishTransfer(queueItem);

        try
        {
            await _driveClient.DeletePermanentlyAsync(remoteFileId, cancellationToken);
            queueItem.Status = TransferStatus.Completed;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);

            await LogAsync(ActivitySeverity.Warning, "RemoteDeletedPermanent",
                $"Excluído permanentemente do Google Drive ({itemName}).",
                null, itemName, cancellationToken);
        }
        catch (Exception ex)
        {
            queueItem.Status = TransferStatus.Failed;
            queueItem.ErrorMessage = ex.Message;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);
            throw;
        }
    }

    public async Task EmptyRemoteTrashAsync(CancellationToken cancellationToken = default)
    {
        var queueItem = CreateTransferItem("empty-trash", "Lixeira do Google Drive", "Lixeira", "Lixeira", null, TransferDirection.Delete, 0);
        queueItem.Status = TransferStatus.InProgress;
        PublishTransfer(queueItem);

        try
        {
            await _driveClient.EmptyTrashAsync(cancellationToken);
            queueItem.Status = TransferStatus.Completed;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);

            await LogAsync(ActivitySeverity.Warning, "TrashEmptied",
                "Lixeira do Google Drive esvaziada permanentemente.",
                null, null, cancellationToken);
        }
        catch (Exception ex)
        {
            queueItem.Status = TransferStatus.Failed;
            queueItem.ErrorMessage = ex.Message;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);
            throw;
        }
    }

    public Task<string> DownloadRemoteFileAsync(
        string remoteFileId,
        string fileName,
        long sizeBytes = 0,
        bool isGoogleWorkspaceDoc = false,
        string? mimeType = null,
        CancellationToken cancellationToken = default)
    {
        var downloadDir = _settingsService.Current.DownloadDirectory;
        if (string.IsNullOrWhiteSpace(downloadDir))
        {
            downloadDir = AppPaths.DefaultDownloadDirectory;
        }

        return DownloadRemoteFileCoreAsync(
            remoteFileId,
            fileName,
            downloadDir,
            treatAsFullFilePath: false,
            sizeBytes,
            isGoogleWorkspaceDoc,
            mimeType,
            existingQueueItem: null,
            cancellationToken);
    }

    public Task<string> DownloadRemoteFileToAsync(
        string remoteFileId,
        string fileName,
        string destinationPathOrDirectory,
        bool treatAsFullFilePath = false,
        long sizeBytes = 0,
        bool isGoogleWorkspaceDoc = false,
        string? mimeType = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(destinationPathOrDirectory))
        {
            return DownloadRemoteFileAsync(remoteFileId, fileName, sizeBytes, isGoogleWorkspaceDoc, mimeType, cancellationToken);
        }

        return DownloadRemoteFileCoreAsync(
            remoteFileId,
            fileName,
            destinationPathOrDirectory,
            treatAsFullFilePath,
            sizeBytes,
            isGoogleWorkspaceDoc,
            mimeType,
            existingQueueItem: null,
            cancellationToken);
    }

    private async Task<string> DownloadRemoteFileCoreAsync(
        string remoteFileId,
        string fileName,
        string destinationPathOrDirectory,
        bool treatAsFullFilePath,
        long sizeBytes,
        bool isGoogleWorkspaceDoc,
        string? mimeType,
        TransferQueueItem? existingQueueItem,
        CancellationToken cancellationToken)
    {
        if (!_driveClient.IsConnected)
        {
            throw new InvalidOperationException("Conta Google Drive não conectada.");
        }

        var safeName = string.IsNullOrWhiteSpace(fileName)
            ? $"arquivo_{remoteFileId}"
            : fileName.Replace('/', '_');

        string? exportMime = null;
        if (isGoogleWorkspaceDoc)
        {
            (exportMime, var ext) = mimeType switch
            {
                "application/vnd.google-apps.document" => ("application/vnd.openxmlformats-officedocument.wordprocessingml.document", ".docx"),
                "application/vnd.google-apps.spreadsheet" => ("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", ".xlsx"),
                "application/vnd.google-apps.presentation" => ("application/vnd.openxmlformats-officedocument.presentationml.presentation", ".pptx"),
                "application/vnd.google-apps.drawing" => ("image/png", ".png"),
                "application/vnd.google-apps.vid" => ((string?)null, ".mp4"),
                _ => ("application/pdf", ".pdf")
            };

            if (!safeName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
            {
                safeName += ext;
            }
        }

        string targetPath;
        if (treatAsFullFilePath)
        {
            targetPath = Path.GetFullPath(destinationPathOrDirectory);
            var parentDir = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(parentDir))
            {
                Directory.CreateDirectory(parentDir);
            }
        }
        else
        {
            Directory.CreateDirectory(destinationPathOrDirectory);
            lock (_downloadPathLock)
            {
                targetPath = GetUniqueDestinationPath(destinationPathOrDirectory, safeName, _reservedDownloadPaths);
                _reservedDownloadPaths.Add(targetPath);
            }
        }

        var queueItem = existingQueueItem ?? CreateTransferItem(
            syncFolderId: "manual-download",
            fileName: Path.GetFileName(targetPath),
            relativePath: Path.GetFileName(targetPath),
            localPath: targetPath,
            remoteFileId: remoteFileId,
            direction: TransferDirection.Download,
            totalBytes: sizeBytes);
        queueItem.IsGoogleWorkspaceDoc = isGoogleWorkspaceDoc;
        queueItem.MimeType = mimeType;
        queueItem.ErrorMessage = null;
        queueItem.CompletedAtUtc = null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _transferCancellations[queueItem.Id] = linkedCts;

        try
        {
            queueItem.Status = TransferStatus.InProgress;
            PublishTransfer(queueItem);

            if (exportMime is not null)
            {
                await _driveClient.ExportFileAsync(
                    remoteFileId,
                    exportMime,
                    targetPath,
                    bytes =>
                    {
                        queueItem.TransferredBytes = bytes;
                        PublishTransfer(queueItem);
                    },
                    linkedCts.Token);
            }
            else
            {
                await DownloadFileWithResumeAsync(
                    remoteFileId: remoteFileId,
                    targetLocalPath: targetPath,
                    knownTotalBytes: sizeBytes,
                    queueItem: queueItem,
                    cancellationToken: linkedCts.Token);
            }

            if (File.Exists(targetPath))
            {
                var actualLen = new FileInfo(targetPath).Length;
                queueItem.TotalBytes = Math.Max(queueItem.TotalBytes, actualLen);
                queueItem.TransferredBytes = queueItem.TotalBytes;
            }

            queueItem.Status = TransferStatus.Completed;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);

            await LogAsync(ActivitySeverity.Success, "ManualDownload",
                $"Baixado para {targetPath}.",
                null, targetPath, cancellationToken);

            return targetPath;
        }
        catch (OperationCanceledException)
        {
            queueItem.Status = TransferStatus.Cancelled;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);
            throw;
        }
        catch (Exception ex)
        {
            queueItem.Status = TransferStatus.Failed;
            queueItem.ErrorMessage = ex.Message;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);
            await LogAsync(ActivitySeverity.Error, "ManualDownloadFailed",
                $"Falha ao baixar {safeName}: {ex.Message}",
                null, targetPath, CancellationToken.None);
            throw;
        }
        finally
        {
            if (!treatAsFullFilePath)
            {
                lock (_downloadPathLock)
                {
                    _reservedDownloadPaths.Remove(targetPath);
                }
            }
            _transferCancellations.TryRemove(queueItem.Id, out _);
        }
    }

    public async Task<IReadOnlyList<DrivePermissionEntry>> GetRemotePermissionsAsync(
        string remoteFileId,
        CancellationToken cancellationToken = default) =>
        await _driveClient.ListPermissionsAsync(remoteFileId, cancellationToken);

    public async Task<string> EnableAnyoneLinkAsync(
        string remoteFileId,
        string itemName,
        bool canEdit,
        CancellationToken cancellationToken = default)
    {
        var role = canEdit ? "writer" : "reader";
        await _driveClient.ShareAnyoneAsync(remoteFileId, role, cancellationToken);
        var link = await _driveClient.GetShareLinkAsync(remoteFileId, cancellationToken)
            ?? $"https://drive.google.com/file/d/{Uri.EscapeDataString(remoteFileId)}/view";

        await LogAsync(ActivitySeverity.Success, "ShareLinkEnabled",
            $"Link compartilhável ({(canEdit ? "edição" : "leitura")}) ativado para {itemName}.",
            null, itemName, cancellationToken);
        return link;
    }

    public async Task DisableAnyoneLinkAsync(
        string remoteFileId,
        string itemName,
        CancellationToken cancellationToken = default)
    {
        var permissions = await _driveClient.ListPermissionsAsync(remoteFileId, cancellationToken);
        var anyone = permissions.FirstOrDefault(p => string.Equals(p.Type, "anyone", StringComparison.OrdinalIgnoreCase));
        if (anyone is not null)
        {
            await _driveClient.RevokePermissionAsync(remoteFileId, anyone.Id, cancellationToken);
            await LogAsync(ActivitySeverity.Info, "ShareLinkRevoked",
                $"Link compartilhável revogado para {itemName}.",
                null, itemName, cancellationToken);
        }
    }

    public async Task<DrivePermissionEntry> ShareWithEmailAsync(
        string remoteFileId,
        string itemName,
        string emailAddress,
        bool canEdit,
        CancellationToken cancellationToken = default)
    {
        var role = canEdit ? "writer" : "reader";
        var perm = await _driveClient.InviteUserPermissionAsync(remoteFileId, emailAddress, role, true, cancellationToken);
        await LogAsync(ActivitySeverity.Success, "SharedWithUser",
            $"Compartilhado ({(canEdit ? "edição" : "leitura")}) com {emailAddress.Trim()}: {itemName}.",
            null, itemName, cancellationToken);
        return perm;
    }

    public async Task RevokeRemotePermissionAsync(
        string remoteFileId,
        string itemName,
        string permissionId,
        CancellationToken cancellationToken = default)
    {
        await _driveClient.RevokePermissionAsync(remoteFileId, permissionId, cancellationToken);
        await LogAsync(ActivitySeverity.Info, "PermissionRevoked",
            $"Permissão removida de {itemName}.",
            null, itemName, cancellationToken);
    }

    public async Task<bool> RetryTransferAsync(string transferId, CancellationToken cancellationToken = default)
    {
        if (!_transfers.TryGetValue(transferId, out var item) || !item.CanRetry)
        {
            return false;
        }

        if (!_driveClient.IsConnected || !IsOnline)
        {
            item.Status = TransferStatus.Failed;
            item.ErrorMessage = !_driveClient.IsConnected
                ? "Conta Google Drive não conectada."
                : "Sem conexão com a internet no momento.";
            item.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(item);
            return false;
        }

        if (item.Direction == TransferDirection.Download)
        {
            if (string.IsNullOrWhiteSpace(item.RemoteFileId))
            {
                item.Status = TransferStatus.Failed;
                item.ErrorMessage = "Arquivo remoto não identificado para retomada.";
                item.CompletedAtUtc = DateTimeOffset.UtcNow;
                PublishTransfer(item);
                return false;
            }

            await DownloadRemoteFileCoreAsync(
                item.RemoteFileId,
                item.FileName,
                item.LocalPath,
                treatAsFullFilePath: true,
                item.TotalBytes,
                item.IsGoogleWorkspaceDoc,
                item.MimeType,
                existingQueueItem: item,
                cancellationToken);

            // Sync tracked metadata when retrying a mapped-folder download.
            if (!string.IsNullOrWhiteSpace(item.SyncFolderId) &&
                item.SyncFolderId != "api-download" &&
                File.Exists(item.LocalPath))
            {
                var syncFolder = await _repository.GetSyncFolderByIdAsync(item.SyncFolderId, CancellationToken.None);
                var remoteNode = await _driveClient.GetFileMetadataAsync(item.RemoteFileId, CancellationToken.None);
                if (syncFolder is not null && remoteNode is not null)
                {
                    var localInfo = new FileInfo(item.LocalPath);
                    var hashes = await FileHashUtility.ComputeHashesAsync(localInfo.FullName, CancellationToken.None);
                    var localModUtc = new DateTimeOffset(localInfo.LastWriteTimeUtc, TimeSpan.Zero);
                    await UpsertTrackedAsync(syncFolder.Id, item.RelativePath, remoteNode, hashes, localInfo.Length, localModUtc, CancellationToken.None);
                }
            }

            return true;
        }

        if (item.Direction == TransferDirection.Upload)
        {
            if (string.IsNullOrWhiteSpace(item.LocalPath) || !File.Exists(item.LocalPath))
            {
                item.Status = TransferStatus.Failed;
                item.ErrorMessage = "Arquivo local não encontrado.";
                item.CompletedAtUtc = DateTimeOffset.UtcNow;
                PublishTransfer(item);
                return false;
            }

            var folder = !string.IsNullOrWhiteSpace(item.SyncFolderId) && item.SyncFolderId != "api-upload"
                ? await _repository.GetSyncFolderByIdAsync(item.SyncFolderId, cancellationToken)
                : null;

            if (folder is not null)
            {
                item.Status = TransferStatus.InProgress;
                item.ErrorMessage = null;
                item.CompletedAtUtc = null;
                PublishTransfer(item);

                try
                {
                    var localFile = new FileInfo(item.LocalPath);
                    item.TotalBytes = localFile.Length;
                    var parentId = !string.IsNullOrWhiteSpace(item.RemoteParentId)
                        ? item.RemoteParentId
                        : await ResolveOrCreateRemoteParentFolderAsync(folder.RemoteFolderId, item.RelativePath, cancellationToken);
                    var hashes = await FileHashUtility.ComputeHashesAsync(localFile.FullName, cancellationToken);
                    await UploadAndTrackAsync(
                        folder,
                        item.RelativePath,
                        localFile,
                        parentId,
                        item.RemoteFileId,
                        hashes,
                        cancellationToken,
                        existingQueueItem: item);
                    return true;
                }
                catch (OperationCanceledException)
                {
                    if (item.Status != TransferStatus.Cancelled)
                    {
                        item.Status = TransferStatus.Cancelled;
                        item.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(item);
                    }
                    throw;
                }
                catch (Exception ex)
                {
                    if (item.Status != TransferStatus.Failed)
                    {
                        item.Status = TransferStatus.Failed;
                        item.ErrorMessage = ex.Message;
                        item.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(item);
                    }
                    throw;
                }
            }

            await UploadSingleFileCoreAsync(
                item.LocalPath,
                item.RemoteParentId ?? "root",
                item.RemoteFileId,
                existingQueueItem: item,
                cancellationToken);
            return true;
        }

        return false;
    }

    private async Task<string> ResolveOrCreateRemoteParentFolderAsync(
        string rootRemoteFolderId,
        string relativeFilePath,
        CancellationToken cancellationToken)
    {
        var dirPart = Path.GetDirectoryName(relativeFilePath)?.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(dirPart) || dirPart == ".")
        {
            return rootRemoteFolderId;
        }

        var currentParentId = rootRemoteFolderId;
        foreach (var segment in dirPart.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var folderNode = await _driveClient.FindOrCreateFolderAsync(segment, currentParentId, cancellationToken);
            currentParentId = folderNode.Id;
        }

        return currentParentId;
    }

    public async Task<int> RetryAllFailedTransfersAsync(CancellationToken cancellationToken = default)
    {
        var retryIds = _transfers.Values
            .Where(t => t.Status == TransferStatus.Failed && t.CanRetry)
            .Select(t => t.Id)
            .ToList();

        var retried = 0;
        foreach (var id in retryIds)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            try
            {
                if (await RetryTransferAsync(id, cancellationToken))
                {
                    retried++;
                }
            }
            catch
            {
                // Individual retry failure stays visible on that transfer item.
            }
        }

        return retried;
    }

    private long GetBandwidthLimitBytesPerSecond() =>
        _settingsService.Current.GetEffectiveBandwidthLimitBytesPerSecond();

    private async Task<RemoteDriveNode> UploadFileWithResumeAsync(
        string syncFolderId,
        FileInfo fileInfo,
        string parentFolderId,
        string? existingRemoteFileId,
        TransferQueueItem queueItem,
        CancellationToken cancellationToken)
    {
        if (_driveClient is not IResumableDriveClient resumableClient)
        {
            return await _driveClient.UploadFileAsync(
                fileInfo.FullName,
                parentFolderId,
                existingRemoteFileId,
                bytes =>
                {
                    queueItem.TransferredBytes = bytes;
                    PublishTransfer(queueItem);
                },
                cancellationToken);
        }

        var resumeRepo = _repository as ITransferResumeRepository;
        var transferKey = $"upload:{syncFolderId}:{fileInfo.FullName}";
        var localMtimeTicks = fileInfo.LastWriteTimeUtc.Ticks;
        var existingResume = resumeRepo is not null
            ? await resumeRepo.GetResumeSessionAsync(transferKey, CancellationToken.None)
            : null;
        string? resumeUri = null;
        if (existingResume is not null &&
            existingResume.LocalMtimeTicks == localMtimeTicks &&
            existingResume.TotalBytes == fileInfo.Length &&
            !string.IsNullOrWhiteSpace(existingResume.UploadSessionUri))
        {
            resumeUri = existingResume.UploadSessionUri;
        }

        string? activeUri = resumeUri;
        long lastPersistedBytes = existingResume?.TransferredBytes ?? 0;

        async Task PersistUploadStateAsync(string? sessionUri, long bytes)
        {
            if (resumeRepo is null || string.IsNullOrWhiteSpace(sessionUri))
            {
                return;
            }

            await resumeRepo.UpsertResumeSessionAsync(new TransferResumeSession
            {
                TransferKey = transferKey,
                Direction = TransferDirection.Upload,
                LocalPath = fileInfo.FullName,
                RemoteFileId = existingRemoteFileId,
                RemoteParentId = parentFolderId,
                UploadSessionUri = sessionUri,
                TotalBytes = fileInfo.Length,
                TransferredBytes = bytes,
                LocalMtimeTicks = localMtimeTicks,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, CancellationToken.None);
        }

        try
        {
            var uploaded = await resumableClient.ResumableUploadAsync(
                fileInfo.FullName,
                parentFolderId,
                existingRemoteFileId,
                resumeUri,
                onSessionCreated: async uri =>
                {
                    activeUri = uri;
                    await PersistUploadStateAsync(uri, 0);
                },
                onBytesTransferred: bytes =>
                {
                    queueItem.TransferredBytes = bytes;
                    PublishTransfer(queueItem);
                    if (!string.IsNullOrWhiteSpace(activeUri) && bytes - lastPersistedBytes >= 1024 * 1024)
                    {
                        lastPersistedBytes = bytes;
                        _ = PersistUploadStateAsync(activeUri, bytes);
                    }
                },
                getBandwidthLimitBytesPerSecond: GetBandwidthLimitBytesPerSecond,
                bandwidthLimiter: _bandwidthLimiter,
                cancellationToken: cancellationToken);

            if (resumeRepo is not null)
            {
                await resumeRepo.DeleteResumeSessionAsync(transferKey, CancellationToken.None);
            }
            return uploaded;
        }
        catch
        {
            await PersistUploadStateAsync(activeUri, queueItem.TransferredBytes);
            throw;
        }
    }

    private async Task DownloadFileWithResumeAsync(
        string remoteFileId,
        string targetLocalPath,
        long knownTotalBytes,
        TransferQueueItem queueItem,
        CancellationToken cancellationToken)
    {
        if (_driveClient is not IResumableDriveClient resumableClient)
        {
            await _driveClient.DownloadFileAsync(
                remoteFileId,
                targetLocalPath,
                bytes =>
                {
                    queueItem.TransferredBytes = bytes;
                    PublishTransfer(queueItem);
                },
                cancellationToken);
            return;
        }

        var resumeRepo = _repository as ITransferResumeRepository;
        var transferKey = $"download:{remoteFileId}:{targetLocalPath}";
        var existingResume = resumeRepo is not null
            ? await resumeRepo.GetResumeSessionAsync(transferKey, CancellationToken.None)
            : null;
        var activeTempPath = existingResume?.TempFilePath;
        long lastPersistedBytes = existingResume?.TransferredBytes ?? 0;

        async Task PersistDownloadStateAsync(string? tempPath, long bytes)
        {
            if (resumeRepo is null || string.IsNullOrWhiteSpace(tempPath))
            {
                return;
            }

            await resumeRepo.UpsertResumeSessionAsync(new TransferResumeSession
            {
                TransferKey = transferKey,
                Direction = TransferDirection.Download,
                LocalPath = targetLocalPath,
                RemoteFileId = remoteFileId,
                TempFilePath = tempPath,
                TotalBytes = knownTotalBytes,
                TransferredBytes = bytes,
                UpdatedAtUtc = DateTimeOffset.UtcNow
            }, CancellationToken.None);
        }

        try
        {
            await resumableClient.ResumableDownloadAsync(
                remoteFileId,
                targetLocalPath,
                resumeTempPath: activeTempPath,
                knownTotalBytes: knownTotalBytes,
                onTempPathAssigned: async tempPath =>
                {
                    activeTempPath = tempPath;
                    await PersistDownloadStateAsync(tempPath, 0);
                },
                onBytesTransferred: bytes =>
                {
                    queueItem.TransferredBytes = bytes;
                    PublishTransfer(queueItem);
                    if (!string.IsNullOrWhiteSpace(activeTempPath) && bytes - lastPersistedBytes >= 1024 * 1024)
                    {
                        lastPersistedBytes = bytes;
                        _ = PersistDownloadStateAsync(activeTempPath, bytes);
                    }
                },
                getBandwidthLimitBytesPerSecond: GetBandwidthLimitBytesPerSecond,
                bandwidthLimiter: _bandwidthLimiter,
                keepTempOnInterrupt: true,
                cancellationToken: cancellationToken);

            if (resumeRepo is not null)
            {
                await resumeRepo.DeleteResumeSessionAsync(transferKey, CancellationToken.None);
            }
        }
        catch
        {
            await PersistDownloadStateAsync(activeTempPath, queueItem.TransferredBytes);
            throw;
        }
    }

    public static string SanitizeRemoteSegment(string name)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return "item";
        }

        var cleaned = name
            .Replace('/', '_')
            .Replace('\\', '_')
            .Replace('\0', '_');

        if (cleaned is "." or "..")
        {
            return "_";
        }

        return cleaned;
    }

    public static string ResolveSafeLocalPath(string rootDirectory, string relativePath)
    {
        var fullRoot = Path.GetFullPath(rootDirectory);
        var rootWithSep = fullRoot.EndsWith(Path.DirectorySeparatorChar)
            ? fullRoot
            : fullRoot + Path.DirectorySeparatorChar;
        var combined = Path.GetFullPath(Path.Combine(fullRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!combined.StartsWith(rootWithSep, comparison))
        {
            throw new UnauthorizedAccessException($"Path traversal blocked for '{relativePath}'.");
        }

        return combined;
    }

    private static string GetUniqueDestinationPath(
        string directory,
        string fileName,
        HashSet<string>? reservedPaths = null)
    {
        var safeFileName = SanitizeRemoteSegment(fileName);
        var candidate = ResolveSafeLocalPath(directory, safeFileName);
        if (!File.Exists(candidate) && (reservedPaths is null || !reservedPaths.Contains(candidate)))
        {
            return candidate;
        }

        var baseName = Path.GetFileNameWithoutExtension(safeFileName);
        var ext = Path.GetExtension(safeFileName);
        var counter = 1;
        while (File.Exists(candidate) || (reservedPaths is not null && reservedPaths.Contains(candidate)))
        {
            candidate = ResolveSafeLocalPath(directory, $"{baseName} ({counter}){ext}");
            counter++;
        }

        return candidate;
    }

    public IReadOnlyList<TransferQueueItem> GetTransferQueueSnapshot() =>
        _transfers.Values
            .OrderByDescending(t => t.CreatedAtUtc)
            .Select(CloneTransfer)
            .ToList();

    public TransferQueueStats GetTransferQueueStats()
    {
        var active = 0;
        var completed = Volatile.Read(ref _prunedCompletedCount);
        var failed = Volatile.Read(ref _prunedFailedCount);
        var cancelled = Volatile.Read(ref _prunedCancelledCount);

        foreach (var item in _transfers.Values)
        {
            switch (item.Status)
            {
                case TransferStatus.Queued:
                case TransferStatus.InProgress:
                    active++;
                    break;
                case TransferStatus.Completed:
                    completed++;
                    break;
                case TransferStatus.Failed:
                    failed++;
                    break;
                case TransferStatus.Cancelled:
                    cancelled++;
                    break;
            }
        }

        return new TransferQueueStats(active, completed, failed, cancelled, active + completed + failed + cancelled);
    }

    public void CancelTransfer(string transferId)
    {
        if (_transferCancellations.TryGetValue(transferId, out var cts))
        {
            cts.Cancel();
        }
    }

    public void ClearCompletedTransfers()
    {
        foreach (var (id, item) in _transfers)
        {
            if (item.Status is TransferStatus.Completed or TransferStatus.Failed or TransferStatus.Cancelled)
            {
                _transfers.TryRemove(id, out _);
            }
        }

        Interlocked.Exchange(ref _prunedCompletedCount, 0);
        Interlocked.Exchange(ref _prunedFailedCount, 0);
        Interlocked.Exchange(ref _prunedCancelledCount, 0);
    }

    public Task<IReadOnlyList<DriveRevisionInfo>> GetFileRevisionsAsync(
        string remoteFileId,
        CancellationToken cancellationToken = default) =>
        _driveClient.ListFileRevisionsAsync(remoteFileId, cancellationToken);

    public async Task<string> DownloadFileRevisionAsync(
        string remoteFileId,
        string revisionId,
        string destinationLocalPath,
        CancellationToken cancellationToken = default)
    {
        await _driveClient.DownloadRevisionAsync(remoteFileId, revisionId, destinationLocalPath, null, cancellationToken);
        await LogAsync(
            ActivitySeverity.Success,
            "RevisionDownloaded",
            $"Versão histórica ({revisionId}) salva em {destinationLocalPath}.",
            null,
            destinationLocalPath,
            cancellationToken);
        return destinationLocalPath;
    }

    public async Task<RemoteDriveNode> RestoreFileRevisionAsync(
        string remoteFileId,
        string itemName,
        string revisionId,
        string? mimeType = null,
        CancellationToken cancellationToken = default)
    {
        var updated = await _driveClient.RestoreRevisionAsync(remoteFileId, revisionId, mimeType, cancellationToken);
        await LogAsync(
            ActivitySeverity.Success,
            "RevisionRestored",
            $"Versão histórica ({revisionId}) restaurada em {itemName}.",
            null,
            itemName,
            cancellationToken);
        return updated;
    }

}
