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
    private async Task PersistActiveAccountIdAsync(string accountId, CancellationToken cancellationToken)
    {
        if (string.Equals(_settingsService.Current.ActiveAccountId, accountId, StringComparison.Ordinal))
        {
            return;
        }

        var current = _settingsService.Current;
        current.ActiveAccountId = accountId;
        await _settingsService.SaveAsync(current, cancellationToken);
    }

    private async Task<IReadOnlyList<LocalSyncFolder>> RestoreAndSyncAccountFoldersAsync(
        DriveAccount account,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(account.EmailAddress))
        {
            await _repository.ReattachSyncFoldersByEmailAsync(account.Id, account.EmailAddress, cancellationToken);
        }

        var existingFolders = (await _repository.GetSyncFoldersByAccountAsync(account.Id, cancellationToken)).ToList();
        var knownPaths = existingFolders
            .Select(f => Path.GetFullPath(f.LocalPath))
            .ToHashSet(StringComparer.Ordinal);

        var profileFolders = await _authManager.LoadAccountSyncFoldersProfileAsync(account.Id, account.EmailAddress, cancellationToken);
        foreach (var saved in profileFolders)
        {
            if (string.IsNullOrWhiteSpace(saved.LocalPath))
            {
                continue;
            }

            var fullPath = Path.GetFullPath(saved.LocalPath);
            if (knownPaths.Contains(fullPath))
            {
                continue;
            }

            Directory.CreateDirectory(fullPath);
            saved.Id = Guid.NewGuid().ToString("N");
            saved.AccountId = account.Id;
            saved.AccountEmail = account.EmailAddress?.Trim().ToLowerInvariant();
            saved.LocalPath = fullPath;
            await _repository.UpsertSyncFolderAsync(saved, cancellationToken);
            existingFolders.Add(saved);
            knownPaths.Add(fullPath);
        }

        var latest = await _repository.GetSyncFoldersByAccountAsync(account.Id, cancellationToken);
        await _authManager.SaveAccountSyncFoldersProfileAsync(account.Id, account.EmailAddress, latest, cancellationToken);
        return latest;
    }

    private async Task PersistCurrentAccountFoldersProfileAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(CurrentAccount.Id) || string.IsNullOrWhiteSpace(CurrentAccount.EmailAddress))
        {
            return;
        }

        try
        {
            var folders = await _repository.GetSyncFoldersByAccountAsync(CurrentAccount.Id, cancellationToken);
            await _authManager.SaveAccountSyncFoldersProfileAsync(CurrentAccount.Id, CurrentAccount.EmailAddress, folders, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not update per-account sync folder profile.");
        }
    }

    public async Task<LocalSyncFolder> AddSyncFolderAsync(
        string localPath,
        string remoteFolderId,
        string remoteFolderName,
        SyncMode mode,
        CancellationToken cancellationToken = default)
    {
        var fullLocalPath = Path.GetFullPath(localPath);
        Directory.CreateDirectory(fullLocalPath);

        var folder = new LocalSyncFolder
        {
            Id = Guid.NewGuid().ToString("N"),
            AccountId = CurrentAccount.Id,
            AccountEmail = CurrentAccount.EmailAddress?.Trim().ToLowerInvariant(),
            LocalPath = fullLocalPath,
            RemoteFolderId = string.IsNullOrWhiteSpace(remoteFolderId) ? "root" : remoteFolderId,
            RemoteFolderName = string.IsNullOrWhiteSpace(remoteFolderName) ? "Meus Arquivos" : remoteFolderName,
            Mode = mode,
            State = FolderSyncState.Idle,
            IsPaused = false
        };

        await _repository.UpsertSyncFolderAsync(folder, cancellationToken);
        await PersistCurrentAccountFoldersProfileAsync(cancellationToken);
        _pendingInitialSyncFolders[folder.Id] = 1;
        var allFolders = await GetSyncFoldersAsync(cancellationToken);
        _watcherService.UpdateWatchers(allFolders);
        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Info, "FolderMapped",
            $"Pasta mapeada: {fullLocalPath} ↔ {folder.RemoteFolderName}.",
            folder.Id, fullLocalPath, cancellationToken);

        if (_driveClient.IsConnected)
        {
            _ = Task.Run(() => TriggerFolderSyncAsync(folder.Id), CancellationToken.None);
        }

        return folder;
    }

    public async Task UpdateFolderCustomizationAsync(
        string folderId,
        string? customAlias,
        string? customColorHex,
        string? customIconKey,
        CancellationToken cancellationToken = default)
    {
        var folderLock = _folderLocks.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await folderLock.WaitAsync(cancellationToken);
        LocalSyncFolder? folder;
        try
        {
            folder = await _repository.GetSyncFolderByIdAsync(folderId, cancellationToken);
            if (folder is null)
            {
                return;
            }

            folder.AccountEmail ??= CurrentAccount.EmailAddress?.Trim().ToLowerInvariant();
            folder.CustomAlias = string.IsNullOrWhiteSpace(customAlias) ? null : customAlias.Trim();
            folder.CustomColorHex = FolderCustomizationPresets.NormalizeColorHex(customColorHex);
            folder.CustomIconKey = string.IsNullOrWhiteSpace(customIconKey) ? null : customIconKey.Trim();

            await _repository.UpsertSyncFolderAsync(folder, cancellationToken);
            await PersistCurrentAccountFoldersProfileAsync(cancellationToken);
        }
        finally
        {
            folderLock.Release();
        }

        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Info, "FolderCustomized",
            $"Personalização salva para {folder.EffectiveDisplayName}.",
            folder.Id, folder.LocalPath, cancellationToken);
    }

    public async Task<LocalSyncFolder> ChangeSyncFolderLocationAsync(
        string folderId,
        string newLocalPath,
        bool moveExistingFiles,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderId))
        {
            throw new ArgumentException("Folder id is required.", nameof(folderId));
        }

        if (string.IsNullOrWhiteSpace(newLocalPath))
        {
            throw new ArgumentException("Destination folder path is required.", nameof(newLocalPath));
        }

        var fullNewPath = Path.GetFullPath(newLocalPath.Trim())
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrWhiteSpace(fullNewPath))
        {
            fullNewPath = Path.DirectorySeparatorChar.ToString();
        }

        if (_folderSyncCancellations.TryGetValue(folderId, out var activeCts))
        {
            activeCts.Cancel();
        }

        var folderLock = _folderLocks.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await folderLock.WaitAsync(cancellationToken);
        LocalSyncFolder? folder;
        string oldLocalPath;
        try
        {
            folder = await _repository.GetSyncFolderByIdAsync(folderId, cancellationToken);
            if (folder is null)
            {
                throw new InvalidOperationException("Sync folder not found.");
            }

            oldLocalPath = Path.GetFullPath(folder.LocalPath)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (string.Equals(oldLocalPath, fullNewPath, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Destination folder must be different from the current folder.");
            }

            var oldPrefix = oldLocalPath == "/" ? "/" : oldLocalPath + Path.DirectorySeparatorChar;
            var newPrefix = fullNewPath == "/" ? "/" : fullNewPath + Path.DirectorySeparatorChar;
            if (fullNewPath.StartsWith(oldPrefix, StringComparison.Ordinal) ||
                oldLocalPath.StartsWith(newPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The new folder cannot be inside or contain the current sync folder.");
            }

            var existingFolders = await GetSyncFoldersAsync(cancellationToken);
            if (existingFolders.Any(f =>
                !string.Equals(f.Id, folderId, StringComparison.Ordinal) &&
                string.Equals(
                    Path.GetFullPath(f.LocalPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    fullNewPath,
                    StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("The selected folder is already configured as another sync folder.");
            }

            // Suspend local watcher for this folder while relocating files so moves are not treated as deletions.
            _watcherService.UpdateWatchers(
                existingFolders.Where(f => !string.Equals(f.Id, folderId, StringComparison.Ordinal)).ToList());

            Directory.CreateDirectory(fullNewPath);

            if (moveExistingFiles)
            {
                if (Directory.Exists(oldLocalPath))
                {
                    await MoveDirectoryContentsAsync(oldLocalPath, fullNewPath, cancellationToken);
                }
            }
            else
            {
                // Clear prior tracked state so missing files in the new empty/separate directory are never trashed remotely.
                var priorEntries = await _repository.GetTrackedFilesByFolderAsync(folderId, cancellationToken);
                foreach (var entry in priorEntries)
                {
                    await _repository.DeleteTrackedFileAsync(entry.Id, cancellationToken);
                }

                folder.TrackedFileCount = 0;
            }

            folder.AccountEmail ??= CurrentAccount.EmailAddress?.Trim().ToLowerInvariant();
            folder.LocalPath = fullNewPath;
            folder.State = folder.IsPaused ? FolderSyncState.Paused : FolderSyncState.Idle;
            folder.LastErrorMessage = null;
            await _repository.UpsertSyncFolderAsync(folder, cancellationToken);
            await PersistCurrentAccountFoldersProfileAsync(cancellationToken);

            var updatedAll = await GetSyncFoldersAsync(cancellationToken);
            _watcherService.UpdateWatchers(updatedAll);
        }
        finally
        {
            folderLock.Release();
        }

        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Info, "FolderLocationChanged",
            moveExistingFiles
                ? $"Pasta alterada e arquivos movidos: {oldLocalPath} -> {fullNewPath}."
                : $"Pasta alterada: {oldLocalPath} -> {fullNewPath}.",
            folder.Id, fullNewPath, cancellationToken);

        if (_driveClient.IsConnected && !folder.IsPaused)
        {
            _ = Task.Run(() => TriggerFolderSyncAsync(folder.Id), CancellationToken.None);
        }

        return folder;
    }

    private static async Task MoveDirectoryContentsAsync(
        string sourceDir,
        string destinationDir,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destinationDir);

        foreach (var filePath in Directory.EnumerateFiles(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(filePath);
            var targetPath = Path.Combine(destinationDir, name);

            if (File.Exists(targetPath))
            {
                // Keep existing destination file if newer or equal; otherwise replace cleanly.
                var srcTime = File.GetLastWriteTimeUtc(filePath);
                var dstTime = File.GetLastWriteTimeUtc(targetPath);
                if (srcTime <= dstTime)
                {
                    continue;
                }

                File.Delete(targetPath);
            }

            try
            {
                File.Move(filePath, targetPath);
            }
            catch (IOException)
            {
                // Cross-filesystem move fallback: copy and verify before removing source file.
                await using (var srcStream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read))
                await using (var dstStream = new FileStream(targetPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    await srcStream.CopyToAsync(dstStream, cancellationToken);
                }

                File.SetLastWriteTimeUtc(targetPath, File.GetLastWriteTimeUtc(filePath));
                File.Delete(filePath);
            }
        }

        foreach (var subDir in Directory.EnumerateDirectories(sourceDir, "*", SearchOption.TopDirectoryOnly))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var name = Path.GetFileName(subDir);
            var targetSubDir = Path.Combine(destinationDir, name);
            await MoveDirectoryContentsAsync(subDir, targetSubDir, cancellationToken);

            try
            {
                if (!Directory.EnumerateFileSystemEntries(subDir).Any())
                {
                    Directory.Delete(subDir, recursive: false);
                }
            }
            catch
            {
                // Non-fatal if an ignored or locked entry kept the subdirectory non-empty.
            }
        }
    }

    public async Task UpdateSyncModeAsync(
        string folderId,
        SyncMode mode,
        CancellationToken cancellationToken = default)
    {
        var folderLock = _folderLocks.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await folderLock.WaitAsync(cancellationToken);
        LocalSyncFolder? folder;
        try
        {
            folder = await _repository.GetSyncFolderByIdAsync(folderId, cancellationToken);
            if (folder is null)
            {
                return;
            }

            folder.AccountEmail ??= CurrentAccount.EmailAddress?.Trim().ToLowerInvariant();
            folder.Mode = mode;
            await _repository.UpsertSyncFolderAsync(folder, cancellationToken);
            await PersistCurrentAccountFoldersProfileAsync(cancellationToken);
        }
        finally
        {
            folderLock.Release();
        }

        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        var modeLabel = mode == SyncMode.TwoWay ? "Sincronização Bidirecional" : "Backup Unidirecional";
        await LogAsync(ActivitySeverity.Info, "ModeChanged",
            $"Modo alterado para {modeLabel} em {folder.LocalPath}.",
            folder.Id, folder.LocalPath, cancellationToken);
    }

    public async Task SetFolderPausedAsync(
        string folderId,
        bool isPaused,
        CancellationToken cancellationToken = default)
    {
        if (isPaused && _folderSyncCancellations.TryGetValue(folderId, out var activeCts))
        {
            activeCts.Cancel();
        }

        var folderLock = _folderLocks.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await folderLock.WaitAsync(cancellationToken);
        LocalSyncFolder? folder;
        try
        {
            folder = await _repository.GetSyncFolderByIdAsync(folderId, cancellationToken);
            if (folder is null)
            {
                return;
            }

            folder.AccountEmail ??= CurrentAccount.EmailAddress?.Trim().ToLowerInvariant();
            folder.IsPaused = isPaused;
            folder.State = isPaused ? FolderSyncState.Paused : FolderSyncState.Idle;
            await _repository.UpsertSyncFolderAsync(folder, cancellationToken);
            await PersistCurrentAccountFoldersProfileAsync(cancellationToken);
        }
        finally
        {
            folderLock.Release();
        }

        if (isPaused)
        {
            foreach (var item in _transfers.Values)
            {
                if (string.Equals(item.SyncFolderId, folderId, StringComparison.Ordinal) &&
                    item.Status is TransferStatus.Queued or TransferStatus.InProgress)
                {
                    CancelTransfer(item.Id);
                }
            }
        }

        if (!isPaused)
        {
            MarkFolderDirtyLocally(folderId);
        }

        var folders = await GetSyncFoldersAsync(cancellationToken);
        _watcherService.UpdateWatchers(folders);
        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Info, isPaused ? "FolderPaused" : "FolderResumed",
            isPaused ? $"Sincronização pausada para {folder.LocalPath}." : $"Sincronização retomada para {folder.LocalPath}.",
            folder.Id, folder.LocalPath, cancellationToken);
    }

    public async Task RemoveSyncFolderAsync(string folderId, CancellationToken cancellationToken = default)
    {
        if (_folderSyncCancellations.TryGetValue(folderId, out var folderCts))
        {
            folderCts.Cancel();
        }

        LocalSyncFolder? folder;
        var folderLock = _folderLocks.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        await folderLock.WaitAsync(cancellationToken);
        try
        {
            folder = await _repository.GetSyncFolderByIdAsync(folderId, cancellationToken);
            if (folder is null)
            {
                return;
            }

            _pendingInitialSyncFolders.TryRemove(folderId, out _);
            await _repository.DeleteSyncFolderAsync(folderId, cancellationToken);
        }
        finally
        {
            folderLock.Release();
        }
        await PersistCurrentAccountFoldersProfileAsync(cancellationToken);
        var folders = await GetSyncFoldersAsync(cancellationToken);
        _watcherService.UpdateWatchers(folders);
        SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

        await LogAsync(ActivitySeverity.Warning, "FolderUnmapped",
            $"Mapeamento removido para {folder.LocalPath} (arquivos locais preservados).",
            null, folder.LocalPath, cancellationToken);
    }

    public Task TriggerSyncAllAsync(CancellationToken cancellationToken = default) =>
        TriggerSyncAllInternalAsync(explicitTrigger: true, cancellationToken);

    private async Task TriggerSyncAllInternalAsync(bool explicitTrigger, CancellationToken cancellationToken)
    {
        if (!_driveClient.IsConnected || !IsOnline)
        {
            if (!_driveClient.IsConnected && explicitTrigger)
            {
                await LogAsync(ActivitySeverity.Warning, "SyncSkipped",
                    "Sincronização ignorada: nenhuma conta Google conectada.", null, null, cancellationToken);
            }
            return;
        }

        var activeFolders = (await GetSyncFoldersAsync(cancellationToken))
            .Where(f => !f.IsPaused)
            .ToList();

        if (activeFolders.Count > 0)
        {
            IReadOnlyList<LocalSyncFolder> foldersToSync = explicitTrigger
                ? activeFolders
                : await FilterFoldersForPeriodicSyncAsync(activeFolders, cancellationToken);

            if (explicitTrigger)
            {
                await EnsureDeltaBaselineTokenAsync(cancellationToken);
            }

            if (foldersToSync.Count > 0)
            {
                Interlocked.Increment(ref _activeSyncCount);
                BeginSyncBatchParticipant(
                    explicitTrigger,
                    foldersToSync.Count == 1 ? foldersToSync[0].EffectiveDisplayName : null,
                    foldersToSync[0].LocalPath);
                try
                {
                    var concurrencyLimit = _settingsService.Current.GetEffectiveTransferConcurrencyLimit();
                    using var gate = concurrencyLimit is int limit ? new SemaphoreSlim(limit, limit) : null;
                    var syncTasks = foldersToSync.Select(async folder =>
                    {
                        if (gate is not null)
                        {
                            await gate.WaitAsync(cancellationToken);
                        }

                        try
                        {
                            await TriggerFolderSyncInternalAsync(folder.Id, explicitTrigger, cancellationToken);
                        }
                        finally
                        {
                            gate?.Release();
                        }
                    });
                    await Task.WhenAll(syncTasks);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeSyncCount);
                    EndSyncBatchParticipant();
                }
            }
        }

        await RefreshAccountInfoAsync(cancellationToken);
    }

    public Task TriggerFolderSyncAsync(string folderId, CancellationToken cancellationToken = default) =>
        TriggerFolderSyncInternalAsync(folderId, explicitTrigger: true, cancellationToken);

    private async Task TriggerFolderSyncInternalAsync(
        string folderId,
        bool explicitTrigger,
        CancellationToken cancellationToken)
    {
        if (!_driveClient.IsConnected || !IsOnline)
        {
            return;
        }

        var folderLock = _folderLocks.GetOrAdd(folderId, _ => new SemaphoreSlim(1, 1));
        if (!await folderLock.WaitAsync(0, cancellationToken))
        {
            return;
        }

        using var folderCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _folderSyncCancellations[folderId] = folderCts;

        Interlocked.Increment(ref _activeSyncCount);
        var syncFailed = false;
        var joinedBatch = false;
        try
        {
            var folder = await _repository.GetSyncFolderByIdAsync(folderId, folderCts.Token);
            if (folder is null || folder.IsPaused)
            {
                return;
            }

            BeginSyncBatchParticipant(explicitTrigger, folder.EffectiveDisplayName, folder.LocalPath);
            joinedBatch = true;

            folder.State = FolderSyncState.Syncing;
            folder.LastErrorMessage = null;
            await _repository.UpsertSyncFolderAsync(folder, folderCts.Token);
            SyncFoldersChanged?.Invoke(this, EventArgs.Empty);

            await LogAsync(ActivitySeverity.Info, "SyncStarted",
                $"Sincronização iniciada: {folder.LocalPath} ↔ {folder.RemoteFolderName}.",
                folder.Id, folder.LocalPath, folderCts.Token);

            var changesCount = await SyncFolderInternalAsync(folder, folderCts.Token);

            var latestFolder = await _repository.GetSyncFolderByIdAsync(folderId, CancellationToken.None) ?? folder;
            latestFolder.State = latestFolder.IsPaused ? FolderSyncState.Paused : FolderSyncState.Idle;
            latestFolder.LastSyncedAtUtc = DateTimeOffset.UtcNow;
            latestFolder.LastErrorMessage = null;
            await _repository.UpsertSyncFolderAsync(latestFolder, CancellationToken.None);

            var isInitialSync = _pendingInitialSyncFolders.TryRemove(folderId, out _);
            RecordBatchFolderCompleted(changesCount, isInitialSync, latestFolder.LocalPath);

            if (isInitialSync)
            {
                await LogAsync(ActivitySeverity.Success, "InitialFolderSyncCompleted",
                    $"Sincronização inicial concluída: {latestFolder.EffectiveDisplayName} ({latestFolder.TrackedFileCount} arquivo(s) sincronizado(s)).",
                    latestFolder.Id, latestFolder.LocalPath, CancellationToken.None);
            }
            else
            {
                var completionMessage = changesCount > 0
                    ? $"Sincronização concluída: {latestFolder.LocalPath} ({changesCount} alteração(ões))."
                    : $"Sincronização concluída: {latestFolder.LocalPath} (sem alterações).";
                await LogAsync(ActivitySeverity.Success, "SyncCompleted",
                    completionMessage,
                    latestFolder.Id, latestFolder.LocalPath, CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
            var latestFolder = await _repository.GetSyncFolderByIdAsync(folderId, CancellationToken.None);
            if (latestFolder is not null)
            {
                latestFolder.State = latestFolder.IsPaused ? FolderSyncState.Paused : FolderSyncState.Idle;
                await _repository.UpsertSyncFolderAsync(latestFolder, CancellationToken.None);
            }
        }
        catch (Exception ex)
        {
            syncFailed = true;
            _logger.LogError(ex, "Sync failed for folder '{FolderId}'.", folderId);
            var folder = await _repository.GetSyncFolderByIdAsync(folderId, CancellationToken.None);
            if (folder is not null)
            {
                folder.State = folder.IsPaused ? FolderSyncState.Paused : FolderSyncState.Error;
                folder.LastErrorMessage = ex.Message;
                await _repository.UpsertSyncFolderAsync(folder, CancellationToken.None);
            }

            RecordBatchError(folder?.LocalPath);

            await LogAsync(ActivitySeverity.Error, "SyncError",
                $"Erro ao sincronizar pasta: {ex.Message}", folderId, folder?.LocalPath, CancellationToken.None);
        }
        finally
        {
            foreach (var stuck in _transfers.Values)
            {
                if (string.Equals(stuck.SyncFolderId, folderId, StringComparison.Ordinal) &&
                    stuck.Status is TransferStatus.Queued or TransferStatus.InProgress)
                {
                    stuck.Status = syncFailed ? TransferStatus.Failed : TransferStatus.Cancelled;
                    stuck.CompletedAtUtc = DateTimeOffset.UtcNow;
                    if (syncFailed && string.IsNullOrWhiteSpace(stuck.ErrorMessage))
                    {
                        stuck.ErrorMessage = "Sync ended with error.";
                    }
                    PublishTransfer(stuck);
                }
            }

            _folderSyncCancellations.TryRemove(folderId, out _);
            Interlocked.Decrement(ref _activeSyncCount);
            if (joinedBatch)
            {
                EndSyncBatchParticipant();
            }
            folderLock.Release();
            SyncFoldersChanged?.Invoke(this, EventArgs.Empty);
        }
    }

}
