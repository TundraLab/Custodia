using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Models;

namespace TundraDrive.Core.Sync;

public sealed partial class DriveSyncService
{
    private const int FullSweepIntervalCycles = 12;
    private readonly ConcurrentDictionary<string, byte> _dirtyLocalFolders = new(StringComparer.Ordinal);
    private int _periodicCyclesSinceFullSweep;

    internal void MarkFolderDirtyLocally(string folderId)
    {
        if (!string.IsNullOrWhiteSpace(folderId))
        {
            _dirtyLocalFolders[folderId] = 0;
        }
    }

    internal async Task EnsureDeltaBaselineTokenAsync(CancellationToken cancellationToken)
    {
        var accountId = CurrentAccount.Id;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return;
        }

        var metaKey = BuildChangesTokenMetaKey(accountId);
        try
        {
            var existing = await _repository.GetSyncMetadataAsync(metaKey, cancellationToken);
            if (!string.IsNullOrWhiteSpace(existing))
            {
                return;
            }

            var startToken = await _driveClient.GetChangesStartPageTokenAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(startToken))
            {
                await _repository.SetSyncMetadataAsync(metaKey, startToken, cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Could not initialize Google Drive Changes startPageToken for account '{AccountId}'.", accountId);
        }
    }

    internal async Task<IReadOnlyList<LocalSyncFolder>> FilterFoldersForPeriodicSyncAsync(
        IReadOnlyList<LocalSyncFolder> activeFolders,
        CancellationToken cancellationToken)
    {
        if (activeFolders.Count == 0)
        {
            return activeFolders;
        }

        var accountId = CurrentAccount.Id;
        if (string.IsNullOrWhiteSpace(accountId))
        {
            return activeFolders;
        }

        var metaKey = BuildChangesTokenMetaKey(accountId);
        string? savedToken;
        try
        {
            savedToken = await _repository.GetSyncMetadataAsync(metaKey, cancellationToken);
        }
        catch
        {
            return activeFolders;
        }

        if (string.IsNullOrWhiteSpace(savedToken))
        {
            await EnsureDeltaBaselineTokenAsync(cancellationToken);
            return activeFolders;
        }

        var forceFullSweep = Interlocked.Increment(ref _periodicCyclesSinceFullSweep) >= FullSweepIntervalCycles;
        if (forceFullSweep)
        {
            Interlocked.Exchange(ref _periodicCyclesSinceFullSweep, 0);
        }

        var changedIds = new HashSet<string>(StringComparer.Ordinal);
        var currentToken = savedToken;
        string? latestStartToken = null;
        var totalRemoteChanges = 0;

        try
        {
            const int maxPagesPerCycle = 25;
            var pageCount = 0;
            while (!string.IsNullOrWhiteSpace(currentToken) && pageCount < maxPagesPerCycle)
            {
                pageCount++;
                var page = await _driveClient.ListChangesAsync(currentToken, pageSize: 200, cancellationToken);
                foreach (var change in page.Changes)
                {
                    totalRemoteChanges++;
                    if (!string.IsNullOrWhiteSpace(change.FileId))
                    {
                        changedIds.Add(change.FileId);
                    }

                    if (!string.IsNullOrWhiteSpace(change.DriveId))
                    {
                        changedIds.Add(change.DriveId);
                    }

                    if (change.File is not null)
                    {
                        if (!string.IsNullOrWhiteSpace(change.File.Id))
                        {
                            changedIds.Add(change.File.Id);
                        }

                        foreach (var parentId in change.File.ParentIds)
                        {
                            if (!string.IsNullOrWhiteSpace(parentId))
                            {
                                changedIds.Add(parentId);
                            }
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(page.NewStartPageToken))
                {
                    latestStartToken = page.NewStartPageToken;
                }

                currentToken = page.NextPageToken;
            }

            if (!string.IsNullOrWhiteSpace(latestStartToken) &&
                !string.Equals(latestStartToken, savedToken, StringComparison.Ordinal))
            {
                await _repository.SetSyncMetadataAsync(metaKey, latestStartToken, cancellationToken);
            }
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Delta sync check via Changes.List failed for '{AccountId}'; falling back to full scan.", accountId);
            await ResetChangesTokenAsync(metaKey, cancellationToken);
            return activeFolders;
        }

        if (forceFullSweep)
        {
            foreach (var folder in activeFolders)
            {
                _dirtyLocalFolders.TryRemove(folder.Id, out _);
            }

            return activeFolders;
        }

        var selected = new List<LocalSyncFolder>();
        var anyRemoteMatched = false;

        foreach (var folder in activeFolders)
        {
            var isFirstSync = !folder.LastSyncedAtUtc.HasValue;
            var hasLocalDirty = _dirtyLocalFolders.TryRemove(folder.Id, out _);
            var hasRemoteMatch = false;

            if (changedIds.Count > 0)
            {
                if (changedIds.Contains(folder.RemoteFolderId))
                {
                    hasRemoteMatch = true;
                }
                else
                {
                    var tracked = await _repository.GetTrackedFilesByFolderAsync(folder.Id, cancellationToken);
                    foreach (var entry in tracked)
                    {
                        if (changedIds.Contains(entry.RemoteFileId) || changedIds.Contains(entry.RemoteParentId))
                        {
                            hasRemoteMatch = true;
                            break;
                        }
                    }
                }
            }

            if (hasRemoteMatch)
            {
                anyRemoteMatched = true;
            }

            if (isFirstSync || hasLocalDirty || hasRemoteMatch)
            {
                selected.Add(folder);
            }
        }

        // If remote changes occurred inside newly created/untracked nested folders that did not match known IDs,
        // fall back safely so changes are never missed.
        if (totalRemoteChanges > 0 && !anyRemoteMatched && selected.Count == 0)
        {
            return activeFolders;
        }

        return selected;
    }

    private async Task ResetChangesTokenAsync(string metaKey, CancellationToken cancellationToken)
    {
        try
        {
            var freshToken = await _driveClient.GetChangesStartPageTokenAsync(cancellationToken);
            if (!string.IsNullOrWhiteSpace(freshToken))
            {
                await _repository.SetSyncMetadataAsync(metaKey, freshToken, cancellationToken);
            }
        }
        catch
        {
        }
    }

    private static string BuildChangesTokenMetaKey(string accountId) =>
        $"changes_page_token:{accountId.Trim().ToLowerInvariant()}";
}
