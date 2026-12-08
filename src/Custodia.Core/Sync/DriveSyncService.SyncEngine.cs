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
    private async Task<int> SyncFolderInternalAsync(LocalSyncFolder folder, CancellationToken cancellationToken)
    {
        var changesCount = 0;
        var trackedAll = await _repository.GetTrackedFilesByFolderAsync(folder.Id, cancellationToken);
        var trackedFiles = new Dictionary<string, TrackedFileEntry>(StringComparer.Ordinal);
        var trackedFolders = new Dictionary<string, TrackedFileEntry>(StringComparer.Ordinal);

        foreach (var entry in trackedAll)
        {
            if (entry.IsFolder)
            {
                trackedFolders[entry.RelativePath] = entry;
            }
            else
            {
                trackedFiles[entry.RelativePath] = entry;
            }
        }

        if (!Directory.Exists(folder.LocalPath))
        {
            if (trackedFiles.Count > 0 || trackedFolders.Count > 0)
            {
                throw new DirectoryNotFoundException(
                    $"Pasta local '{folder.LocalPath}' não foi encontrada ou está desmontada. Sincronização abortada para proteger seus arquivos no Google Drive.");
            }

            Directory.CreateDirectory(folder.LocalPath);
        }

        var ignorePatterns = _settingsService.Current.IgnorePatterns;

        var localFiles = ScanLocalFiles(folder.LocalPath, ignorePatterns);
        var localDirs = ScanLocalDirectories(folder.LocalPath, ignorePatterns);
        var localDirSet = new HashSet<string>(localDirs, StringComparer.Ordinal);
        var remoteTree = await ScanRemoteTreeAsync(folder.RemoteFolderId, cancellationToken);

        var remoteFoldersByRelPath = remoteTree.FoldersByRelativePath;
        var remoteFilesByRelPath = remoteTree.FilesByRelativePath;
        var trashedAny = false;

        // Collect all previously synced folder paths (explicit folder rows + ancestor paths of tracked files).
        var previouslySyncedDirs = new HashSet<string>(trackedFolders.Keys, StringComparer.Ordinal);
        foreach (var fileRelPath in trackedFiles.Keys)
        {
            foreach (var ancestorDir in EnumerateAncestorDirectories(fileRelPath))
            {
                previouslySyncedDirs.Add(ancestorDir);
            }
        }

        // 1. Whole-folder deletion: folder deleted remotely on Drive -> trash entire local folder once.
        var remoteDeletedDirs = FilterTopMostFolders(previouslySyncedDirs.Where(relDir =>
            !remoteFoldersByRelPath.ContainsKey(relDir) &&
            Directory.Exists(ResolveSafeLocalPath(folder.LocalPath, relDir))));

        if (remoteDeletedDirs.Count > 0)
        {
            if (folder.Mode == SyncMode.TwoWay)
            {
                foreach (var relDir in remoteDeletedDirs)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var localDirPath = ResolveSafeLocalPath(folder.LocalPath, relDir);
                    var dirPrefix = relDir + "/";
                    var totalBytes = localFiles
                        .Where(kv => kv.Key.StartsWith(dirPrefix, StringComparison.Ordinal))
                        .Sum(kv => kv.Value.Length);
                    trackedFolders.TryGetValue(relDir, out var trackedDir);

                    var deleteQueueItem = CreateTransferItem(
                        folder.Id,
                        Path.GetFileName(relDir),
                        relDir,
                        localDirPath,
                        trackedDir?.RemoteFileId,
                        TransferDirection.Delete,
                        totalBytes);
                    deleteQueueItem.Status = TransferStatus.InProgress;
                    PublishTransfer(deleteQueueItem);

                    try
                    {
                        SuppressWatcherForFolder(folder.Id);
                        try
                        {
                            MoveLocalDirectoryToSystemTrash(localDirPath);
                        }
                        finally
                        {
                            ReleaseWatcherSuppressionDelayed(folder.Id);
                        }

                        deleteQueueItem.TransferredBytes = totalBytes;
                        deleteQueueItem.Status = TransferStatus.Completed;
                        deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(deleteQueueItem);
                    }
                    catch (OperationCanceledException)
                    {
                        deleteQueueItem.Status = TransferStatus.Cancelled;
                        deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(deleteQueueItem);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        deleteQueueItem.Status = TransferStatus.Failed;
                        deleteQueueItem.ErrorMessage = ex.Message;
                        deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(deleteQueueItem);
                        throw;
                    }

                    await RemoveTrackedSubtreeAsync(relDir, trackedFolders, trackedFiles, cancellationToken);
                    RemoveSubtreeFromMap(localFiles, relDir);
                    localDirs.RemoveAll(d => string.Equals(d, relDir, StringComparison.Ordinal) || d.StartsWith(dirPrefix, StringComparison.Ordinal));
                    localDirSet.RemoveWhere(d => string.Equals(d, relDir, StringComparison.Ordinal) || d.StartsWith(dirPrefix, StringComparison.Ordinal));
                    changesCount++;

                    await LogAsync(ActivitySeverity.Info, "LocalTrashed",
                        $"Pasta movida para lixeira local após exclusão remota: {relDir}.",
                        folder.Id, relDir, cancellationToken);
                }
            }
            else
            {
                // In OneWayBackup, keep local directories intact and clear stale remote folder tracking rows.
                foreach (var relDir in remoteDeletedDirs)
                {
                    var dirPrefix = relDir + "/";
                    var staleFolderKeys = trackedFolders.Keys
                        .Where(k => string.Equals(k, relDir, StringComparison.Ordinal) || k.StartsWith(dirPrefix, StringComparison.Ordinal))
                        .ToList();
                    foreach (var key in staleFolderKeys)
                    {
                        if (trackedFolders.Remove(key, out var staleDir))
                        {
                            await _repository.DeleteTrackedFileAsync(staleDir.Id, cancellationToken);
                        }
                    }
                }
            }
        }

        // 2. Whole-folder deletion: folder deleted locally on PC -> trash entire remote folder once.
        var localDeletedDirs = FilterTopMostFolders(previouslySyncedDirs.Where(relDir =>
            remoteFoldersByRelPath.ContainsKey(relDir) &&
            !localDirSet.Contains(relDir) &&
            !Directory.Exists(ResolveSafeLocalPath(folder.LocalPath, relDir))));

        foreach (var relDir in localDeletedDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!remoteFoldersByRelPath.TryGetValue(relDir, out var remoteDir))
            {
                continue;
            }

            var dirPrefix = relDir + "/";
            var localDirPath = ResolveSafeLocalPath(folder.LocalPath, relDir);
            var totalBytes = remoteFilesByRelPath
                .Where(kv => kv.Key.StartsWith(dirPrefix, StringComparison.Ordinal))
                .Sum(kv => kv.Value.SizeBytes);

            var deleteQueueItem = CreateTransferItem(
                folder.Id,
                remoteDir.Name,
                relDir,
                localDirPath,
                remoteDir.Id,
                TransferDirection.Delete,
                totalBytes);
            deleteQueueItem.Status = TransferStatus.InProgress;
            PublishTransfer(deleteQueueItem);

            try
            {
                await _driveClient.TrashFileAsync(remoteDir.Id, cancellationToken);

                deleteQueueItem.TransferredBytes = totalBytes;
                deleteQueueItem.Status = TransferStatus.Completed;
                deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                PublishTransfer(deleteQueueItem);
            }
            catch (OperationCanceledException)
            {
                deleteQueueItem.Status = TransferStatus.Cancelled;
                deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                PublishTransfer(deleteQueueItem);
                throw;
            }
            catch (Exception ex)
            {
                deleteQueueItem.Status = TransferStatus.Failed;
                deleteQueueItem.ErrorMessage = ex.Message;
                deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                PublishTransfer(deleteQueueItem);
                throw;
            }

            trashedAny = true;
            changesCount++;
            await RemoveTrackedSubtreeAsync(relDir, trackedFolders, trackedFiles, cancellationToken);
            RemoveSubtreeFromMap(remoteFoldersByRelPath, relDir);
            RemoveSubtreeFromMap(remoteFilesByRelPath, relDir);

            await LogAsync(ActivitySeverity.Warning, "RemoteTrashed",
                $"Exclusão local segura: pasta enviada para Lixeira do Google Drive ({relDir}).",
                folder.Id, relDir, cancellationToken);
        }

        var concurrencyLimit = _settingsService.Current.GetEffectiveTransferConcurrencyLimit();
        using var transferGate = concurrencyLimit is int limit ? new SemaphoreSlim(limit, limit) : null;
        using var remoteFolderGate = new SemaphoreSlim(1, 1);
        var transferErrors = new ConcurrentQueue<Exception>();

        async Task RunTransferAsync(TransferQueueItem? preQueuedItem, Func<Task> action)
        {
            if (transferGate is not null)
            {
                try
                {
                    await transferGate.WaitAsync(cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    if (preQueuedItem is not null)
                    {
                        preQueuedItem.Status = TransferStatus.Cancelled;
                        preQueuedItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(preQueuedItem);
                    }
                    throw;
                }
            }

            try
            {
                await action();
                Interlocked.Increment(ref changesCount);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                transferErrors.Enqueue(ex);
            }
            finally
            {
                transferGate?.Release();
            }
        }

        var localTransferTasks = new List<Task>();

        foreach (var (relPath, localFile) in localFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();

            trackedFiles.TryGetValue(relPath, out var tracked);
            remoteFilesByRelPath.TryGetValue(relPath, out var remoteFile);

            var hashes = await FileHashUtility.ComputeHashesAsync(localFile.FullName, cancellationToken);
            var localModUtc = new DateTimeOffset(localFile.LastWriteTimeUtc, TimeSpan.Zero);

            if (remoteFile is not null)
            {
                if (string.Equals(hashes.Md5Hex, remoteFile.Md5Checksum, StringComparison.OrdinalIgnoreCase))
                {
                    if (tracked is null ||
                        !string.Equals(tracked.RemoteFileId, remoteFile.Id, StringComparison.Ordinal) ||
                        !string.Equals(tracked.Md5Hash, hashes.Md5Hex, StringComparison.OrdinalIgnoreCase) ||
                        tracked.SizeBytes != localFile.Length)
                    {
                        await UpsertTrackedAsync(folder.Id, relPath, remoteFile, hashes, localFile.Length, localModUtc, cancellationToken);
                    }
                    continue;
                }

                if (folder.Mode == SyncMode.OneWayBackup)
                {
                    var capturedRelPath = relPath;
                    var capturedLocalFile = localFile;
                    var capturedRemoteFile = remoteFile;
                    var capturedHashes = hashes;
                    var queued = CreateTransferItem(
                        folder.Id,
                        capturedLocalFile.Name,
                        capturedRelPath,
                        capturedLocalFile.FullName,
                        capturedRemoteFile.Id,
                        TransferDirection.Upload,
                        capturedLocalFile.Length);
                    localTransferTasks.Add(RunTransferAsync(queued, () =>
                        UploadAndTrackAsync(folder, capturedRelPath, capturedLocalFile, capturedRemoteFile.ParentIds.FirstOrDefault() ?? folder.RemoteFolderId, capturedRemoteFile.Id, capturedHashes, cancellationToken, queued)));
                    continue;
                }

                var localChangedSinceTrack = tracked is null ||
                    !string.Equals(tracked.Md5Hash, hashes.Md5Hex, StringComparison.OrdinalIgnoreCase);
                var remoteChangedSinceTrack = tracked is null ||
                    (!string.IsNullOrWhiteSpace(remoteFile.Md5Checksum)
                        ? !string.Equals(tracked.Md5Hash, remoteFile.Md5Checksum, StringComparison.OrdinalIgnoreCase)
                        : remoteFile.SizeBytes != tracked.SizeBytes ||
                          Math.Abs((remoteFile.ModifiedTimeUtc - tracked.RemoteModifiedAtUtc).TotalSeconds) >= 2);

                if (localChangedSinceTrack && !remoteChangedSinceTrack)
                {
                    var capturedRelPath = relPath;
                    var capturedLocalFile = localFile;
                    var capturedRemoteFile = remoteFile;
                    var capturedHashes = hashes;
                    var queued = CreateTransferItem(
                        folder.Id,
                        capturedLocalFile.Name,
                        capturedRelPath,
                        capturedLocalFile.FullName,
                        capturedRemoteFile.Id,
                        TransferDirection.Upload,
                        capturedLocalFile.Length);
                    localTransferTasks.Add(RunTransferAsync(queued, () =>
                        UploadAndTrackAsync(folder, capturedRelPath, capturedLocalFile, capturedRemoteFile.ParentIds.FirstOrDefault() ?? folder.RemoteFolderId, capturedRemoteFile.Id, capturedHashes, cancellationToken, queued)));
                }
                else if (!localChangedSinceTrack && remoteChangedSinceTrack)
                {
                    var capturedRelPath = relPath;
                    var capturedLocalFile = localFile;
                    var capturedRemoteFile = remoteFile;
                    var queued = CreateTransferItem(
                        folder.Id,
                        capturedRemoteFile.Name,
                        capturedRelPath,
                        capturedLocalFile.FullName,
                        capturedRemoteFile.Id,
                        TransferDirection.Download,
                        capturedRemoteFile.SizeBytes);
                    localTransferTasks.Add(RunTransferAsync(queued, () =>
                        DownloadAndTrackAsync(folder, capturedRelPath, capturedLocalFile.FullName, capturedRemoteFile, cancellationToken, queued)));
                }
                else
                {
                    var capturedRelPath = relPath;
                    var capturedLocalFile = localFile;
                    var capturedRemoteFile = remoteFile;
                    var capturedHashes = hashes;
                    var capturedModUtc = localModUtc;
                    localTransferTasks.Add(RunTransferAsync(null, () =>
                        ResolveConflictAsync(folder, capturedRelPath, capturedLocalFile, capturedHashes, capturedModUtc, capturedRemoteFile, cancellationToken)));
                }
            }
            else if (tracked is not null)
            {
                if (folder.Mode == SyncMode.TwoWay)
                {
                    var deleteQueueItem = CreateTransferItem(
                        folder.Id,
                        localFile.Name,
                        relPath,
                        localFile.FullName,
                        tracked.RemoteFileId,
                        TransferDirection.Delete,
                        localFile.Length);
                    deleteQueueItem.Status = TransferStatus.InProgress;
                    PublishTransfer(deleteQueueItem);

                    try
                    {
                        SuppressWatcherForFolder(folder.Id);
                        try
                        {
                            MoveLocalFileToSystemTrash(localFile.FullName);
                        }
                        finally
                        {
                            ReleaseWatcherSuppressionDelayed(folder.Id);
                        }

                        deleteQueueItem.TransferredBytes = localFile.Length;
                        deleteQueueItem.Status = TransferStatus.Completed;
                        deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(deleteQueueItem);
                    }
                    catch (OperationCanceledException)
                    {
                        deleteQueueItem.Status = TransferStatus.Cancelled;
                        deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(deleteQueueItem);
                        throw;
                    }
                    catch (Exception ex)
                    {
                        deleteQueueItem.Status = TransferStatus.Failed;
                        deleteQueueItem.ErrorMessage = ex.Message;
                        deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                        PublishTransfer(deleteQueueItem);
                        throw;
                    }

                    await _repository.DeleteTrackedFileAsync(tracked.Id, cancellationToken);
                    changesCount++;
                    await LogAsync(ActivitySeverity.Info, "LocalTrashed",
                        $"Arquivo movido para lixeira local após exclusão remota: {relPath}.",
                        folder.Id, relPath, cancellationToken);
                }
                else
                {
                    // In OneWayBackup, keep the local file without re-uploading after Drive deletion
                    // unless the local file is edited again.
                    var localModifiedSinceBackup = !string.Equals(tracked.Md5Hash, hashes.Md5Hex, StringComparison.OrdinalIgnoreCase);
                    if (localModifiedSinceBackup)
                    {
                        var capturedRelPath = relPath;
                        var capturedLocalFile = localFile;
                        var capturedHashes = hashes;
                        var queued = CreateTransferItem(
                            folder.Id,
                            capturedLocalFile.Name,
                            capturedRelPath,
                            capturedLocalFile.FullName,
                            null,
                            TransferDirection.Upload,
                            capturedLocalFile.Length);
                        localTransferTasks.Add(RunTransferAsync(queued, async () =>
                        {
                            var parentId = await EnsureRemoteParentFolderAsync(folder.RemoteFolderId, capturedRelPath, remoteFoldersByRelPath, remoteFolderGate, cancellationToken);
                            await UploadAndTrackAsync(folder, capturedRelPath, capturedLocalFile, parentId, null, capturedHashes, cancellationToken, queued);
                        }));
                    }
                    else if (!string.IsNullOrEmpty(tracked.RemoteFileId))
                    {
                        tracked.RemoteFileId = string.Empty;
                        tracked.RemoteParentId = string.Empty;
                        await _repository.UpsertTrackedFileAsync(tracked, cancellationToken);
                    }
                }
            }
            else
            {
                var capturedRelPath = relPath;
                var capturedLocalFile = localFile;
                var capturedHashes = hashes;
                var queued = CreateTransferItem(
                    folder.Id,
                    capturedLocalFile.Name,
                    capturedRelPath,
                    capturedLocalFile.FullName,
                    null,
                    TransferDirection.Upload,
                    capturedLocalFile.Length);
                localTransferTasks.Add(RunTransferAsync(queued, async () =>
                {
                    var parentId = await EnsureRemoteParentFolderAsync(folder.RemoteFolderId, capturedRelPath, remoteFoldersByRelPath, remoteFolderGate, cancellationToken);
                    await UploadAndTrackAsync(folder, capturedRelPath, capturedLocalFile, parentId, null, capturedHashes, cancellationToken, queued);
                }));
            }
        }

        if (localTransferTasks.Count > 0)
        {
            await Task.WhenAll(localTransferTasks);
        }

        foreach (var (relPath, tracked) in trackedFiles)
        {
            if (localFiles.ContainsKey(relPath))
            {
                continue;
            }

            if (remoteFilesByRelPath.TryGetValue(relPath, out var remoteFile))
            {
                var deleteQueueItem = CreateTransferItem(
                    folder.Id,
                    remoteFile.Name,
                    relPath,
                    Path.Combine(folder.LocalPath, relPath.Replace('/', Path.DirectorySeparatorChar)),
                    remoteFile.Id,
                    TransferDirection.Delete,
                    remoteFile.SizeBytes);
                deleteQueueItem.Status = TransferStatus.InProgress;
                PublishTransfer(deleteQueueItem);

                try
                {
                    // Safe deletion: move to Drive Trash (Trashed = true)
                    await _driveClient.TrashFileAsync(remoteFile.Id, cancellationToken);

                    deleteQueueItem.TransferredBytes = remoteFile.SizeBytes;
                    deleteQueueItem.Status = TransferStatus.Completed;
                    deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                    PublishTransfer(deleteQueueItem);
                }
                catch (OperationCanceledException)
                {
                    deleteQueueItem.Status = TransferStatus.Cancelled;
                    deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                    PublishTransfer(deleteQueueItem);
                    throw;
                }
                catch (Exception ex)
                {
                    deleteQueueItem.Status = TransferStatus.Failed;
                    deleteQueueItem.ErrorMessage = ex.Message;
                    deleteQueueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
                    PublishTransfer(deleteQueueItem);
                    throw;
                }

                trashedAny = true;
                changesCount++;
                await LogAsync(ActivitySeverity.Warning, "RemoteTrashed",
                    $"Exclusão local segura: arquivo enviado para Lixeira do Google Drive ({relPath}).",
                    folder.Id, relPath, cancellationToken);
            }

            await _repository.DeleteTrackedFileAsync(tracked.Id, cancellationToken);
        }

        if (trashedAny)
        {
            await Task.Delay(750, cancellationToken);
            await RefreshAccountInfoAsync(cancellationToken);
        }

        if (folder.Mode == SyncMode.TwoWay)
        {
            var remoteDownloadTasks = new List<Task>();
            foreach (var (relPath, remoteFile) in remoteFilesByRelPath)
            {
                if (localFiles.ContainsKey(relPath) || trackedFiles.ContainsKey(relPath))
                {
                    continue;
                }

                if (SyncIgnoreMatcher.IsIgnored(relPath, ignorePatterns))
                {
                    continue;
                }

                var capturedRelPath = relPath;
                var capturedRemoteFile = remoteFile;
                var targetLocalPath = ResolveSafeLocalPath(folder.LocalPath, capturedRelPath);
                var queued = CreateTransferItem(
                    folder.Id,
                    capturedRemoteFile.Name,
                    capturedRelPath,
                    targetLocalPath,
                    capturedRemoteFile.Id,
                    TransferDirection.Download,
                    capturedRemoteFile.SizeBytes);
                remoteDownloadTasks.Add(RunTransferAsync(queued, () =>
                    DownloadAndTrackAsync(folder, capturedRelPath, targetLocalPath, capturedRemoteFile, cancellationToken, queued)));
            }

            if (remoteDownloadTasks.Count > 0)
            {
                await Task.WhenAll(remoteDownloadTasks);
            }

            // Ensure empty remote folders also exist locally in TwoWay mode.
            foreach (var relDir in remoteFoldersByRelPath.Keys.OrderBy(k => k.Length))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (SyncIgnoreMatcher.IsIgnored(relDir + "/", ignorePatterns) || trackedFolders.ContainsKey(relDir))
                {
                    continue;
                }

                var targetDir = ResolveSafeLocalPath(folder.LocalPath, relDir);
                if (!Directory.Exists(targetDir))
                {
                    SuppressWatcherForFolder(folder.Id);
                    try
                    {
                        Directory.CreateDirectory(targetDir);
                    }
                    finally
                    {
                        ReleaseWatcherSuppressionDelayed(folder.Id);
                    }

                    localDirs.Add(relDir);
                    localDirSet.Add(relDir);
                    changesCount++;
                    NotifyBatchWorkStartedIfNeeded(folder.EffectiveDisplayName, folder.LocalPath);
                }
            }
        }

        // Ensure empty local subdirectories also exist in Drive.
        foreach (var relDir in localDirs)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!remoteFoldersByRelPath.ContainsKey(relDir))
            {
                NotifyBatchWorkStartedIfNeeded(folder.EffectiveDisplayName, folder.LocalPath);
                await EnsureRemoteParentFolderAsync(folder.RemoteFolderId, $"{relDir}/.dir-placeholder", remoteFoldersByRelPath, remoteFolderGate, cancellationToken);
                Interlocked.Increment(ref changesCount);
            }
        }

        // Persist tracked folder rows for synced directories so whole-folder deletion works both ways.
        foreach (var (relDir, remoteDir) in remoteFoldersByRelPath)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var localDirPath = ResolveSafeLocalPath(folder.LocalPath, relDir);
            if (!Directory.Exists(localDirPath))
            {
                continue;
            }

            if (!trackedFolders.TryGetValue(relDir, out var existingDir) ||
                !string.Equals(existingDir.RemoteFileId, remoteDir.Id, StringComparison.Ordinal))
            {
                await UpsertTrackedFolderAsync(folder.Id, relDir, remoteDir, localDirPath, existingDir, cancellationToken);
            }
        }

        if (!transferErrors.IsEmpty)
        {
            if (transferErrors.Count == 1 && transferErrors.TryDequeue(out var singleErr))
            {
                throw singleErr;
            }

            throw new AggregateException($"{transferErrors.Count} transferência(s) falharam durante a sincronização.", transferErrors.ToArray());
        }

        return changesCount;
    }

    private async Task ResolveConflictAsync(
        LocalSyncFolder folder,
        string relPath,
        FileInfo localFile,
        FileHashResult localHashes,
        DateTimeOffset localModUtc,
        RemoteDriveNode remoteFile,
        CancellationToken cancellationToken)
    {
        var policy = _settingsService.Current.ConflictPolicy;

        if (policy == ConflictResolutionPolicy.AskBeforeOverwrite)
        {
            var choice = await ResolveConflictInteractivelyOrFallbackAsync(
                folder,
                relPath,
                localFile,
                localModUtc,
                remoteFile,
                cancellationToken);

            switch (choice)
            {
                case SyncConflictResolutionChoice.KeepLocal:
                    await UploadAndTrackAsync(
                        folder,
                        relPath,
                        localFile,
                        remoteFile.ParentIds.FirstOrDefault() ?? folder.RemoteFolderId,
                        remoteFile.Id,
                        localHashes,
                        cancellationToken);
                    await LogAsync(ActivitySeverity.Info, "ConflictResolvedLocal",
                        $"Conflito resolvido mantendo o arquivo local em {relPath}.",
                        folder.Id, relPath, cancellationToken);
                    return;

                case SyncConflictResolutionChoice.KeepRemote:
                    await DownloadAndTrackAsync(folder, relPath, localFile.FullName, remoteFile, cancellationToken);
                    await LogAsync(ActivitySeverity.Info, "ConflictResolvedRemote",
                        $"Conflito resolvido mantendo a versão do Google Drive em {relPath}.",
                        folder.Id, relPath, cancellationToken);
                    return;

                case SyncConflictResolutionChoice.Skip:
                    RecordBatchConflict();
                    await LogAsync(ActivitySeverity.Warning, "ConflictSkipped",
                        $"Conflito ignorado pelo usuário em {relPath}; nenhuma versão foi sobrescrita.",
                        folder.Id, relPath, cancellationToken);
                    return;

                case SyncConflictResolutionChoice.KeepBoth:
                default:
                    await PreserveLocalCopyAndDownloadRemoteAsync(folder, relPath, localFile, remoteFile, cancellationToken);
                    return;
            }
        }

        if (policy == ConflictResolutionPolicy.RenameConflictCopy)
        {
            await PreserveLocalCopyAndDownloadRemoteAsync(folder, relPath, localFile, remoteFile, cancellationToken);
            return;
        }

        var preferLocal = policy switch
        {
            ConflictResolutionPolicy.PreferLocal => true,
            ConflictResolutionPolicy.PreferRemote => false,
            ConflictResolutionPolicy.KeepNewest => localModUtc >= remoteFile.ModifiedTimeUtc,
            _ => false
        };

        if (preferLocal)
        {
            await UploadAndTrackAsync(
                folder,
                relPath,
                localFile,
                remoteFile.ParentIds.FirstOrDefault() ?? folder.RemoteFolderId,
                remoteFile.Id,
                localHashes,
                cancellationToken);
        }
        else
        {
            await DownloadAndTrackAsync(folder, relPath, localFile.FullName, remoteFile, cancellationToken);
        }
    }

    private async Task PreserveLocalCopyAndDownloadRemoteAsync(
        LocalSyncFolder folder,
        string relPath,
        FileInfo localFile,
        RemoteDriveNode remoteFile,
        CancellationToken cancellationToken)
    {
        var conflictCopyPath = BuildConflictCopyPath(localFile.FullName);
        File.Copy(localFile.FullName, conflictCopyPath, overwrite: false);
        await DownloadAndTrackAsync(folder, relPath, localFile.FullName, remoteFile, cancellationToken);
        RecordBatchConflict();
        await LogAsync(ActivitySeverity.Warning, "ConflictRenamed",
            $"Conflito detectado em {relPath}; cópia local preservada como {Path.GetFileName(conflictCopyPath)}.",
            folder.Id, relPath, cancellationToken);
    }

    private async Task<SyncConflictResolutionChoice> ResolveConflictInteractivelyOrFallbackAsync(
        LocalSyncFolder folder,
        string relPath,
        FileInfo localFile,
        DateTimeOffset localModUtc,
        RemoteDriveNode remoteFile,
        CancellationToken cancellationToken)
    {
        lock (_syncBatchLock)
        {
            if (_batchStickyConflictChoice is { } existingSticky)
            {
                return existingSticky;
            }
        }

        var resolver = ConflictResolver;
        if (resolver is null)
        {
            return SyncConflictResolutionChoice.KeepBoth;
        }

        await _conflictPromptGate.WaitAsync(cancellationToken);
        try
        {
            lock (_syncBatchLock)
            {
                if (_batchStickyConflictChoice is { } existingStickyAfterWait)
                {
                    return existingStickyAfterWait;
                }
            }

            var request = new SyncConflictRequest(
                SyncFolderId: folder.Id,
                FolderDisplayName: folder.EffectiveDisplayName,
                RelativePath: relPath,
                LocalPath: localFile.FullName,
                LocalSizeBytes: localFile.Length,
                LocalModifiedUtc: localModUtc,
                RemoteFileId: remoteFile.Id,
                RemoteFileName: remoteFile.Name,
                RemoteMimeType: remoteFile.MimeType,
                RemoteSizeBytes: remoteFile.SizeBytes,
                RemoteModifiedUtc: remoteFile.ModifiedTimeUtc,
                RemoteThumbnailLink: remoteFile.ThumbnailLink);

            var decision = await resolver(request, cancellationToken);
            if (decision.ApplyToRemaining && decision.Choice != SyncConflictResolutionChoice.Skip)
            {
                lock (_syncBatchLock)
                {
                    _batchStickyConflictChoice = decision.Choice;
                }
            }

            return decision.Choice;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Interactive conflict prompt failed for '{RelativePath}'; preserving conflict copy safely.", relPath);
            return SyncConflictResolutionChoice.KeepBoth;
        }
        finally
        {
            _conflictPromptGate.Release();
        }
    }

    private async Task UploadAndTrackAsync(
        LocalSyncFolder folder,
        string relPath,
        FileInfo localFile,
        string remoteParentId,
        string? existingRemoteFileId,
        FileHashResult hashes,
        CancellationToken cancellationToken,
        TransferQueueItem? existingQueueItem = null)
    {
        var queueItem = existingQueueItem ?? CreateTransferItem(
            folder.Id,
            localFile.Name,
            relPath,
            localFile.FullName,
            existingRemoteFileId,
            TransferDirection.Upload,
            localFile.Length);
        queueItem.RemoteParentId = remoteParentId;
        queueItem.TotalBytes = localFile.Length;
        queueItem.ErrorMessage = null;
        queueItem.CompletedAtUtc = null;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _transferCancellations[queueItem.Id] = linkedCts;

        try
        {
            queueItem.Status = TransferStatus.InProgress;
            PublishTransfer(queueItem);

            var uploaded = await UploadFileWithResumeAsync(
                syncFolderId: folder.Id,
                fileInfo: localFile,
                parentFolderId: remoteParentId,
                existingRemoteFileId: existingRemoteFileId,
                queueItem: queueItem,
                cancellationToken: linkedCts.Token);

            queueItem.RemoteFileId = uploaded.Id;
            queueItem.TransferredBytes = queueItem.TotalBytes;
            queueItem.Status = TransferStatus.Completed;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);

            var localModUtc = new DateTimeOffset(localFile.LastWriteTimeUtc, TimeSpan.Zero);
            await UpsertTrackedAsync(folder.Id, relPath, uploaded, hashes, localFile.Length, localModUtc, cancellationToken);

            await LogAsync(ActivitySeverity.Success, "Uploaded",
                $"Enviado para o Drive ({folder.RemoteFolderName}): {localFile.FullName}.",
                folder.Id, localFile.FullName, cancellationToken);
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
            await LogAsync(ActivitySeverity.Error, "UploadFailed",
                $"Falha ao enviar {localFile.Name}: {ex.Message}",
                folder.Id, localFile.FullName, CancellationToken.None);
            throw;
        }
        finally
        {
            _transferCancellations.TryRemove(queueItem.Id, out _);
        }
    }

    private async Task DownloadAndTrackAsync(
        LocalSyncFolder folder,
        string relPath,
        string targetLocalPath,
        RemoteDriveNode remoteFile,
        CancellationToken cancellationToken,
        TransferQueueItem? existingQueueItem = null)
    {
        var queueItem = existingQueueItem ?? CreateTransferItem(
            folder.Id,
            remoteFile.Name,
            relPath,
            targetLocalPath,
            remoteFile.Id,
            TransferDirection.Download,
            remoteFile.SizeBytes);

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _transferCancellations[queueItem.Id] = linkedCts;

        SuppressWatcherForFolder(folder.Id);
        try
        {
            queueItem.TotalBytes = remoteFile.SizeBytes;
            queueItem.ErrorMessage = null;
            queueItem.CompletedAtUtc = null;
            queueItem.Status = TransferStatus.InProgress;
            PublishTransfer(queueItem);

            await DownloadFileWithResumeAsync(
                remoteFileId: remoteFile.Id,
                targetLocalPath: targetLocalPath,
                knownTotalBytes: remoteFile.SizeBytes,
                queueItem: queueItem,
                cancellationToken: linkedCts.Token);

            if (File.Exists(targetLocalPath))
            {
                File.SetLastWriteTimeUtc(targetLocalPath, remoteFile.ModifiedTimeUtc.UtcDateTime);
            }

            var hashes = await FileHashUtility.ComputeHashesAsync(targetLocalPath, cancellationToken);
            var localInfo = new FileInfo(targetLocalPath);

            queueItem.TransferredBytes = queueItem.TotalBytes;
            queueItem.Status = TransferStatus.Completed;
            queueItem.CompletedAtUtc = DateTimeOffset.UtcNow;
            PublishTransfer(queueItem);

            await UpsertTrackedAsync(
                folder.Id,
                relPath,
                remoteFile,
                hashes,
                localInfo.Length,
                new DateTimeOffset(localInfo.LastWriteTimeUtc, TimeSpan.Zero),
                cancellationToken);

            await LogAsync(ActivitySeverity.Success, "Downloaded",
                $"Baixado do Drive para {targetLocalPath}.",
                folder.Id, targetLocalPath, cancellationToken);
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
            await LogAsync(ActivitySeverity.Error, "DownloadFailed",
                $"Falha ao baixar {remoteFile.Name}: {ex.Message}",
                folder.Id, targetLocalPath, CancellationToken.None);
            throw;
        }
        finally
        {
            _transferCancellations.TryRemove(queueItem.Id, out _);
            ReleaseWatcherSuppressionDelayed(folder.Id);
        }
    }

    private async Task UpsertTrackedAsync(
        string syncFolderId,
        string relPath,
        RemoteDriveNode remoteFile,
        FileHashResult hashes,
        long sizeBytes,
        DateTimeOffset localModUtc,
        CancellationToken cancellationToken)
    {
        var existing = await _repository.GetTrackedFileAsync(syncFolderId, relPath, cancellationToken);
        var entry = existing ?? new TrackedFileEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            SyncFolderId = syncFolderId,
            RelativePath = relPath
        };

        entry.RemoteFileId = remoteFile.Id;
        entry.RemoteParentId = remoteFile.ParentIds.FirstOrDefault() ?? string.Empty;
        entry.IsFolder = false;
        entry.Md5Hash = hashes.Md5Hex;
        entry.Sha256Hash = hashes.Sha256Hex;
        entry.SizeBytes = sizeBytes;
        entry.LocalModifiedAtUtc = localModUtc;
        entry.RemoteModifiedAtUtc = remoteFile.ModifiedTimeUtc;
        entry.LastSyncedAtUtc = DateTimeOffset.UtcNow;

        await _repository.UpsertTrackedFileAsync(entry, cancellationToken);
    }

    private async Task UpsertTrackedFolderAsync(
        string syncFolderId,
        string relDir,
        RemoteDriveNode remoteDir,
        string localDirPath,
        TrackedFileEntry? existing,
        CancellationToken cancellationToken)
    {
        var dirInfo = new DirectoryInfo(localDirPath);
        var entry = existing ?? await _repository.GetTrackedFileAsync(syncFolderId, relDir, cancellationToken) ?? new TrackedFileEntry
        {
            Id = Guid.NewGuid().ToString("N"),
            SyncFolderId = syncFolderId,
            RelativePath = relDir
        };

        entry.RemoteFileId = remoteDir.Id;
        entry.RemoteParentId = remoteDir.ParentIds.FirstOrDefault() ?? string.Empty;
        entry.IsFolder = true;
        entry.Md5Hash = null;
        entry.Sha256Hash = null;
        entry.SizeBytes = 0;
        entry.LocalModifiedAtUtc = dirInfo.Exists
            ? new DateTimeOffset(dirInfo.LastWriteTimeUtc, TimeSpan.Zero)
            : DateTimeOffset.UtcNow;
        entry.RemoteModifiedAtUtc = remoteDir.ModifiedTimeUtc;
        entry.LastSyncedAtUtc = DateTimeOffset.UtcNow;

        await _repository.UpsertTrackedFileAsync(entry, cancellationToken);
    }

    private async Task RemoveTrackedSubtreeAsync(
        string relDir,
        Dictionary<string, TrackedFileEntry> trackedFolders,
        Dictionary<string, TrackedFileEntry> trackedFiles,
        CancellationToken cancellationToken)
    {
        var prefix = relDir + "/";

        var folderKeys = trackedFolders.Keys
            .Where(k => string.Equals(k, relDir, StringComparison.Ordinal) || k.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();
        foreach (var key in folderKeys)
        {
            if (trackedFolders.Remove(key, out var entry))
            {
                await _repository.DeleteTrackedFileAsync(entry.Id, cancellationToken);
            }
        }

        var fileKeys = trackedFiles.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();
        foreach (var key in fileKeys)
        {
            if (trackedFiles.Remove(key, out var entry))
            {
                await _repository.DeleteTrackedFileAsync(entry.Id, cancellationToken);
            }
        }
    }

    private static void RemoveSubtreeFromMap<T>(Dictionary<string, T> map, string relDir)
    {
        var prefix = relDir + "/";
        var keys = map.Keys
            .Where(k => string.Equals(k, relDir, StringComparison.Ordinal) || k.StartsWith(prefix, StringComparison.Ordinal))
            .ToList();
        foreach (var key in keys)
        {
            map.Remove(key);
        }
    }

    private static IEnumerable<string> EnumerateAncestorDirectories(string relativeFilePath)
    {
        var normalized = relativeFilePath.Replace('\\', '/').Trim('/');
        var idx = normalized.IndexOf('/');
        while (idx > 0)
        {
            yield return normalized[..idx];
            idx = normalized.IndexOf('/', idx + 1);
        }
    }

    private static List<string> FilterTopMostFolders(IEnumerable<string> folderPaths)
    {
        var ordered = folderPaths
            .Select(p => p.Replace('\\', '/').Trim('/'))
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(p => p.Length)
            .ThenBy(p => p, StringComparer.Ordinal)
            .ToList();

        var topMost = new List<string>();
        foreach (var candidate in ordered)
        {
            var hasSelectedAncestor = topMost.Any(parent =>
                candidate.StartsWith(parent + "/", StringComparison.Ordinal));
            if (!hasSelectedAncestor)
            {
                topMost.Add(candidate);
            }
        }

        return topMost;
    }

    private async Task<string> EnsureRemoteParentFolderAsync(
        string rootRemoteFolderId,
        string relativeFilePath,
        Dictionary<string, RemoteDriveNode> remoteFoldersByRelPath,
        SemaphoreSlim folderGate,
        CancellationToken cancellationToken)
    {
        var dirPart = Path.GetDirectoryName(relativeFilePath)?.Replace('\\', '/');
        if (string.IsNullOrWhiteSpace(dirPart) || dirPart == ".")
        {
            return rootRemoteFolderId;
        }

        await folderGate.WaitAsync(cancellationToken);
        try
        {
            if (remoteFoldersByRelPath.TryGetValue(dirPart, out var existing))
            {
                return existing.Id;
            }

            var segments = dirPart.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var currentParentId = rootRemoteFolderId;
            var builtPath = string.Empty;

            foreach (var segment in segments)
            {
                builtPath = string.IsNullOrEmpty(builtPath) ? segment : $"{builtPath}/{segment}";
                if (remoteFoldersByRelPath.TryGetValue(builtPath, out var found))
                {
                    currentParentId = found.Id;
                    continue;
                }

                var created = await _driveClient.CreateFolderAsync(segment, currentParentId, cancellationToken);
                remoteFoldersByRelPath[builtPath] = created;
                currentParentId = created.Id;
            }

            return currentParentId;
        }
        finally
        {
            folderGate.Release();
        }
    }

    private async Task<RemoteTreeSnapshot> ScanRemoteTreeAsync(
        string rootFolderId,
        CancellationToken cancellationToken)
    {
        var foldersByPath = new ConcurrentDictionary<string, RemoteDriveNode>(StringComparer.Ordinal);
        var filesByPath = new ConcurrentDictionary<string, RemoteDriveNode>(StringComparer.Ordinal);
        var visitedFolderIds = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        using var concurrencyGate = new SemaphoreSlim(6, 6);

        async Task ScanFolderRecursiveAsync(string folderId, string prefix)
        {
            if (!visitedFolderIds.TryAdd(folderId, 0))
            {
                return;
            }

            IReadOnlyList<RemoteDriveNode> children;
            await concurrencyGate.WaitAsync(cancellationToken);
            try
            {
                children = await _driveClient.ListChildrenAsync(folderId, foldersOnly: false, cancellationToken);
            }
            finally
            {
                concurrencyGate.Release();
            }

            var subTasks = new List<Task>();
            foreach (var child in children)
            {
                if (child.Trashed ||
                    string.Equals(child.MimeType, "application/vnd.google-apps.shortcut", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var safeName = SanitizeRemoteSegment(child.Name);
                var relPath = string.IsNullOrEmpty(prefix) ? safeName : $"{prefix}/{safeName}";

                if (child.IsFolder)
                {
                    foldersByPath[relPath] = child;
                    subTasks.Add(ScanFolderRecursiveAsync(child.Id, relPath));
                }
                else if (child.IsGoogleWorkspaceDoc)
                {
                    _logger.LogDebug("Skipping native Google Workspace file '{FileName}' during binary sync.", relPath);
                }
                else
                {
                    filesByPath[relPath] = child;
                }
            }

            if (subTasks.Count > 0)
            {
                await Task.WhenAll(subTasks);
            }
        }

        await ScanFolderRecursiveAsync(rootFolderId, string.Empty);

        return new RemoteTreeSnapshot(
            new Dictionary<string, RemoteDriveNode>(foldersByPath, StringComparer.Ordinal),
            new Dictionary<string, RemoteDriveNode>(filesByPath, StringComparer.Ordinal));
    }

    private static Dictionary<string, FileInfo> ScanLocalFiles(
        string rootLocalPath,
        IReadOnlyList<string> ignorePatterns)
    {
        var result = new Dictionary<string, FileInfo>(StringComparer.Ordinal);
        var rootInfo = new DirectoryInfo(rootLocalPath);
        if (!rootInfo.Exists)
        {
            return result;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var file in rootInfo.EnumerateFiles("*", options))
        {
            var relPath = Path.GetRelativePath(rootLocalPath, file.FullName).Replace('\\', '/');
            if (SyncIgnoreMatcher.IsIgnored(relPath, ignorePatterns))
            {
                continue;
            }

            result[relPath] = file;
        }

        return result;
    }

    private static List<string> ScanLocalDirectories(
        string rootLocalPath,
        IReadOnlyList<string> ignorePatterns)
    {
        var result = new List<string>();
        var rootInfo = new DirectoryInfo(rootLocalPath);
        if (!rootInfo.Exists)
        {
            return result;
        }

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint
        };

        foreach (var dir in rootInfo.EnumerateDirectories("*", options))
        {
            var relPath = Path.GetRelativePath(rootLocalPath, dir.FullName).Replace('\\', '/').Trim('/');
            if (string.IsNullOrWhiteSpace(relPath) || SyncIgnoreMatcher.IsIgnored(relPath + "/", ignorePatterns))
            {
                continue;
            }

            result.Add(relPath);
        }

        return result;
    }

    private static string BuildConflictCopyPath(string originalPath)
    {
        var dir = Path.GetDirectoryName(originalPath) ?? string.Empty;
        var name = Path.GetFileNameWithoutExtension(originalPath);
        var ext = Path.GetExtension(originalPath);
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
        return Path.Combine(dir, $"{name}.conflito-{stamp}{ext}");
    }

    internal string? TrashDirectoryOverride { get; set; }

    private void MoveLocalFileToSystemTrash(string localFilePath) =>
        MoveLocalPathToSystemTrash(localFilePath, isDirectory: false);

    private void MoveLocalDirectoryToSystemTrash(string localDirPath) =>
        MoveLocalPathToSystemTrash(localDirPath, isDirectory: true);

    private void MoveLocalPathToSystemTrash(string localPath, bool isDirectory)
    {
        var normalizedPath = isDirectory
            ? Path.TrimEndingDirectorySeparator(localPath)
            : localPath;

        if (isDirectory ? !Directory.Exists(normalizedPath) : !File.Exists(normalizedPath))
        {
            return;
        }

        string? infoFile = null;
        try
        {
            var trashBase = !string.IsNullOrWhiteSpace(TrashDirectoryOverride)
                ? TrashDirectoryOverride
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share", "Trash");
            var trashFiles = Path.Combine(trashBase, "files");
            var trashInfo = Path.Combine(trashBase, "info");
            Directory.CreateDirectory(trashFiles);
            Directory.CreateDirectory(trashInfo);

            var itemName = Path.GetFileName(normalizedPath);
            var destName = $"{DateTime.UtcNow:yyyyMMddHHmmss}_{Guid.NewGuid():N}_{itemName}";
            var destPath = Path.Combine(trashFiles, destName);
            infoFile = Path.Combine(trashInfo, $"{destName}.trashinfo");

            var trashMetadata = $"""
                [Trash Info]
                Path={EncodeFreeDesktopTrashPath(normalizedPath)}
                DeletionDate={DateTime.Now:yyyy-MM-ddTHH:mm:ss}
                """;
            File.WriteAllText(infoFile, trashMetadata);

            if (isDirectory)
            {
                Directory.Move(normalizedPath, destPath);
            }
            else
            {
                File.Move(normalizedPath, destPath, overwrite: true);
            }
        }
        catch
        {
            if (!string.IsNullOrEmpty(infoFile) && File.Exists(infoFile))
            {
                try
                {
                    File.Delete(infoFile);
                }
                catch
                {
                }
            }

            if (isDirectory)
            {
                if (Directory.Exists(normalizedPath))
                {
                    Directory.Delete(normalizedPath, recursive: true);
                }
            }
            else if (File.Exists(normalizedPath))
            {
                File.Delete(normalizedPath);
            }
        }
    }

    internal static string EncodeFreeDesktopTrashPath(string fullPath)
    {
        var normalized = Path.GetFullPath(fullPath);
        var hasRoot = normalized.StartsWith('/');
        var encodedSegments = normalized
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Select(Uri.EscapeDataString);
        var joined = string.Join('/', encodedSegments);
        return hasRoot ? "/" + joined : joined;
    }

}
