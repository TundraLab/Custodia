using TundraDrive.Core.Configuration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Sync;
using TundraDrive.Core.VirtualDrive;

namespace TundraDrive.Core.Integration;

public sealed class FileManagerStatusResolver : IDisposable
{
    private readonly IDriveSyncService _syncService;
    private readonly ISyncStateRepository _repository;
    private readonly IAppSettingsService _settingsService;
    private readonly IVirtualDriveService? _virtualDrive;
    private readonly SemaphoreSlim _refreshGate = new(1, 1);

    private volatile IReadOnlyList<CachedSyncFolder> _cachedFolders = [];
    private int _dirty = 1;
    private int _hasLoadedOnce;
    private int _disposed;

    public FileManagerStatusResolver(
        IDriveSyncService syncService,
        ISyncStateRepository repository,
        IAppSettingsService settingsService,
        IVirtualDriveService? virtualDrive = null)
    {
        _syncService = syncService;
        _repository = repository;
        _settingsService = settingsService;
        _virtualDrive = virtualDrive;

        _syncService.SyncFoldersChanged += OnSyncFoldersChanged;
        _syncService.AccountChanged += OnAccountChanged;
        _syncService.TransferUpdated += OnTransferUpdated;
        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    public void InvalidateCache()
    {
        Interlocked.Exchange(ref _dirty, 1);
    }

    public async Task RefreshCacheAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            await RefreshCacheInternalAsync(cancellationToken);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public async Task<FileManagerPathStatus> ResolveStatusAsync(string rawPath, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var normalizedPath = NormalizeLocalPath(rawPath);
        if (string.IsNullOrWhiteSpace(normalizedPath))
        {
            return CreateOutsideStatus(string.Empty);
        }

        if (_virtualDrive is not null &&
            _virtualDrive.TryResolvePath(normalizedPath, out var vfsItem) &&
            vfsItem is not null)
        {
            var canCopyVfsLink = !string.IsNullOrWhiteSpace(vfsItem.RemoteId) &&
                                 !string.Equals(vfsItem.RemoteId, "root", StringComparison.Ordinal) &&
                                 !string.Equals(vfsItem.RemoteId, "virtual-root", StringComparison.Ordinal) &&
                                 !string.Equals(vfsItem.RemoteId, "shared-with-me", StringComparison.Ordinal);

            return new FileManagerPathStatus(
                State: vfsItem.IsSyncing ? "syncing" : "synced",
                Emblem: vfsItem.IsSyncing ? FileManagerEmblems.EmblemSyncing : FileManagerEmblems.EmblemSynced,
                IsSyncRoot: vfsItem.IsVirtualRoot,
                FolderId: null,
                FolderName: "Custódia",
                RemoteId: vfsItem.RemoteId,
                IsFolder: vfsItem.IsFolder,
                IsPaused: false,
                CanSyncNow: true,
                CanOpenDrive: !string.IsNullOrWhiteSpace(vfsItem.DriveUrl),
                CanCopyLink: canCopyVfsLink,
                CanTogglePause: false,
                CanAddFolder: false,
                CanUpload: false,
                CanShowInApp: true,
                DriveUrl: vfsItem.DriveUrl);
        }

        if (_virtualDrive is not null &&
            _virtualDrive.IsMounted &&
            IsPathInsideRoot(normalizedPath, _virtualDrive.MountPath))
        {
            return new FileManagerPathStatus(
                State: "synced",
                Emblem: FileManagerEmblems.EmblemSynced,
                IsSyncRoot: false,
                FolderId: null,
                FolderName: "Custódia",
                RemoteId: null,
                IsFolder: Directory.Exists(normalizedPath),
                IsPaused: false,
                CanSyncNow: true,
                CanOpenDrive: false,
                CanCopyLink: false,
                CanTogglePause: false,
                CanAddFolder: false,
                CanUpload: false,
                CanShowInApp: true,
                DriveUrl: "https://drive.google.com/drive/my-drive");
        }

        var folders = await EnsureCacheAsync(cancellationToken);
        var match = MatchFolder(normalizedPath, folders);
        if (match is null)
        {
            return CreateOutsideStatus(normalizedPath);
        }

        var folder = match.Folder;
        var isSyncRoot = string.Equals(normalizedPath, match.NormalizedLocalPath, StringComparison.Ordinal);
        var relPath = isSyncRoot
            ? string.Empty
            : normalizedPath[match.PrefixWithSeparator.Length..].Replace(Path.DirectorySeparatorChar, '/');

        TrackedFileEntry? tracked = null;
        if (!isSyncRoot && !string.IsNullOrEmpty(relPath))
        {
            match.EntriesByRelPath.TryGetValue(relPath, out tracked);
        }

        var isDir = isSyncRoot || Directory.Exists(normalizedPath) || (tracked?.IsFolder ?? false);
        var isFolderPaused = folder.IsPaused || folder.State == FolderSyncState.Paused;

        if (!isSyncRoot && SyncIgnoreMatcher.IsIgnored(relPath, _settingsService.Current.IgnorePatterns))
        {
            return new FileManagerPathStatus(
                State: "ignored",
                Emblem: string.Empty,
                IsSyncRoot: false,
                FolderId: folder.Id,
                FolderName: folder.EffectiveDisplayName,
                RemoteId: null,
                IsFolder: isDir,
                IsPaused: isFolderPaused,
                CanSyncNow: true,
                CanOpenDrive: false,
                CanCopyLink: false,
                CanTogglePause: true,
                CanAddFolder: false,
                CanUpload: false,
                CanShowInApp: true,
                DriveUrl: null);
        }

        var (hasActiveTransfer, hasFailedTransfer) = CheckTransferMatches(
            folder.Id,
            normalizedPath,
            relPath,
            isSyncRoot,
            isDir);

        var isFolderSynced = isSyncRoot &&
            (folder.LastSyncedAtUtc.HasValue || folder.TrackedFileCount > 0 || match.EntriesByRelPath.Count > 0);
        var hasTrackedDescendants = !isSyncRoot && isDir && match.TrackedAncestorDirs.Contains(relPath);

        string state;
        string emblem;
        if (isFolderPaused)
        {
            state = "paused";
            emblem = FileManagerEmblems.EmblemPaused;
        }
        else if (hasActiveTransfer || (isSyncRoot && folder.State == FolderSyncState.Syncing))
        {
            state = "syncing";
            emblem = FileManagerEmblems.EmblemSyncing;
        }
        else if (hasFailedTransfer || (isSyncRoot && folder.State == FolderSyncState.Error))
        {
            state = "error";
            emblem = FileManagerEmblems.EmblemError;
        }
        else if (tracked is not null || isFolderSynced || hasTrackedDescendants)
        {
            state = "synced";
            emblem = FileManagerEmblems.EmblemSynced;
        }
        else
        {
            state = "untracked";
            emblem = string.Empty;
        }

        var remoteId = isSyncRoot ? folder.RemoteFolderId : tracked?.RemoteFileId;
        var remoteIsFolder = isSyncRoot || isDir || (tracked?.IsFolder ?? false);
        var driveUrl = BuildDriveUrl(remoteId, remoteIsFolder);

        return new FileManagerPathStatus(
            State: state,
            Emblem: emblem,
            IsSyncRoot: isSyncRoot,
            FolderId: folder.Id,
            FolderName: folder.EffectiveDisplayName,
            RemoteId: remoteId,
            IsFolder: isDir,
            IsPaused: isFolderPaused,
            CanSyncNow: true,
            CanOpenDrive: !string.IsNullOrWhiteSpace(remoteId),
            CanCopyLink: !string.IsNullOrWhiteSpace(remoteId) && !string.Equals(remoteId, "root", StringComparison.Ordinal),
            CanTogglePause: true,
            CanAddFolder: false,
            CanUpload: false,
            CanShowInApp: true,
            DriveUrl: driveUrl);
    }

    public async Task<IReadOnlyDictionary<string, FileManagerPathStatus>> ResolveStatusBatchAsync(
        IEnumerable<string> rawPaths,
        CancellationToken cancellationToken = default)
    {
        var results = new Dictionary<string, FileManagerPathStatus>(StringComparer.Ordinal);
        foreach (var path in rawPaths)
        {
            if (string.IsNullOrWhiteSpace(path) || results.ContainsKey(path))
            {
                continue;
            }

            results[path] = await ResolveStatusAsync(path, cancellationToken);
        }

        return results;
    }

    public async Task<LocalSyncFolder?> FindOwningFolderAsync(string rawPath, CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeLocalPath(rawPath);
        if (string.IsNullOrWhiteSpace(normalized))
        {
            return null;
        }

        var folders = await EnsureCacheAsync(cancellationToken);
        return MatchFolder(normalized, folders)?.Folder;
    }

    public static string NormalizeLocalPath(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var cleaned = ShellCliArguments.NormalizePathArg(rawPath);
        if (string.IsNullOrWhiteSpace(cleaned))
        {
            return string.Empty;
        }

        try
        {
            var full = Path.GetFullPath(cleaned);
            return full.Length > 1
                ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                : full;
        }
        catch
        {
            return cleaned;
        }
    }

    public static string? BuildDriveUrl(string? remoteId, bool isFolder)
    {
        if (string.IsNullOrWhiteSpace(remoteId))
        {
            return null;
        }

        if (string.Equals(remoteId, "root", StringComparison.Ordinal))
        {
            return "https://drive.google.com/drive/my-drive";
        }

        var escaped = Uri.EscapeDataString(remoteId);
        return isFolder
            ? $"https://drive.google.com/drive/folders/{escaped}"
            : $"https://drive.google.com/file/d/{escaped}/view";
    }

    private async Task<IReadOnlyList<CachedSyncFolder>> EnsureCacheAsync(CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _dirty) == 0 && Volatile.Read(ref _hasLoadedOnce) == 1)
        {
            return _cachedFolders;
        }

        await _refreshGate.WaitAsync(cancellationToken);
        try
        {
            if (Volatile.Read(ref _dirty) == 0 && Volatile.Read(ref _hasLoadedOnce) == 1)
            {
                return _cachedFolders;
            }

            return await RefreshCacheInternalAsync(cancellationToken);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    private async Task<IReadOnlyList<CachedSyncFolder>> RefreshCacheInternalAsync(CancellationToken cancellationToken)
    {
        Interlocked.Exchange(ref _dirty, 0);

        var folders = await _syncService.GetSyncFoldersAsync(cancellationToken) ?? [];
        var list = new List<CachedSyncFolder>(folders.Count);

        foreach (var folder in folders)
        {
            if (string.IsNullOrWhiteSpace(folder.LocalPath))
            {
                continue;
            }

            var normalizedLocal = NormalizeLocalPath(folder.LocalPath);
            if (string.IsNullOrWhiteSpace(normalizedLocal))
            {
                continue;
            }

            var prefixWithSep = normalizedLocal == "/"
                ? "/"
                : normalizedLocal + Path.DirectorySeparatorChar;

            var entries = await _repository.GetTrackedFilesByFolderAsync(folder.Id, cancellationToken) ?? [];
            var entryMap = new Dictionary<string, TrackedFileEntry>(StringComparer.Ordinal);
            var ancestorDirs = new HashSet<string>(StringComparer.Ordinal);

            foreach (var entry in entries)
            {
                var rel = (entry.RelativePath ?? string.Empty).Replace('\\', '/').Trim('/');
                if (string.IsNullOrEmpty(rel))
                {
                    continue;
                }

                entryMap[rel] = entry;
                AddAncestorDirectories(rel, entry.IsFolder, ancestorDirs);
            }

            list.Add(new CachedSyncFolder(folder, normalizedLocal, prefixWithSep, entryMap, ancestorDirs));
        }

        list.Sort((a, b) => b.NormalizedLocalPath.Length.CompareTo(a.NormalizedLocalPath.Length));
        _cachedFolders = list;
        Interlocked.Exchange(ref _hasLoadedOnce, 1);
        return list;
    }

    private static void AddAncestorDirectories(string relPath, bool isFolder, HashSet<string> target)
    {
        var idx = relPath.IndexOf('/');
        while (idx > 0)
        {
            target.Add(relPath[..idx]);
            idx = relPath.IndexOf('/', idx + 1);
        }

        if (isFolder)
        {
            target.Add(relPath);
        }
    }

    private static CachedSyncFolder? MatchFolder(string normalizedPath, IReadOnlyList<CachedSyncFolder> folders)
    {
        foreach (var candidate in folders)
        {
            if (string.Equals(normalizedPath, candidate.NormalizedLocalPath, StringComparison.Ordinal) ||
                normalizedPath.StartsWith(candidate.PrefixWithSeparator, StringComparison.Ordinal))
            {
                return candidate;
            }
        }

        return null;
    }

    private (bool HasActive, bool HasFailed) CheckTransferMatches(
        string folderId,
        string fullPath,
        string relPath,
        bool isSyncRoot,
        bool isDir)
    {
        var snapshot = _syncService.GetTransferQueueSnapshot();
        if (snapshot is null || snapshot.Count == 0)
        {
            return (false, false);
        }

        var fullPathPrefix = fullPath == "/"
            ? "/"
            : fullPath + Path.DirectorySeparatorChar;
        var relPrefix = string.IsNullOrEmpty(relPath) ? string.Empty : relPath + "/";

        var hasActive = false;
        var hasFailed = false;

        foreach (var item in snapshot)
        {
            if (item.Status is not (TransferStatus.Queued or TransferStatus.InProgress or TransferStatus.Failed))
            {
                continue;
            }

            var matchesFolder = string.Equals(item.SyncFolderId, folderId, StringComparison.Ordinal);
            var matched = false;

            if (!string.IsNullOrWhiteSpace(item.LocalPath))
            {
                var itemFull = NormalizeLocalPath(item.LocalPath);
                if (string.Equals(itemFull, fullPath, StringComparison.Ordinal) ||
                    (isDir && itemFull.StartsWith(fullPathPrefix, StringComparison.Ordinal)))
                {
                    matched = true;
                }
            }

            if (!matched && matchesFolder)
            {
                if (isSyncRoot)
                {
                    matched = true;
                }
                else if (!string.IsNullOrWhiteSpace(item.RelativePath))
                {
                    var itemRel = item.RelativePath.Replace('\\', '/').Trim('/');
                    if (string.Equals(itemRel, relPath, StringComparison.Ordinal) ||
                        (isDir && !string.IsNullOrEmpty(relPrefix) && itemRel.StartsWith(relPrefix, StringComparison.Ordinal)))
                    {
                        matched = true;
                    }
                }
            }

            if (!matched)
            {
                continue;
            }

            if (item.Status is TransferStatus.Queued or TransferStatus.InProgress)
            {
                hasActive = true;
            }
            else if (item.Status == TransferStatus.Failed)
            {
                hasFailed = true;
            }

            if (hasActive && hasFailed)
            {
                break;
            }
        }

        return (hasActive, hasFailed);
    }

    private static bool IsPathInsideRoot(string normalizedPath, string rootPath)
    {
        var normalizedRoot = NormalizeLocalPath(rootPath);
        if (string.IsNullOrWhiteSpace(normalizedRoot))
        {
            return false;
        }

        if (string.Equals(normalizedPath, normalizedRoot, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = normalizedRoot == "/" ? "/" : normalizedRoot + Path.DirectorySeparatorChar;
        return normalizedPath.StartsWith(prefix, StringComparison.Ordinal);
    }

    private static FileManagerPathStatus CreateOutsideStatus(string normalizedPath)
    {
        var isDir = !string.IsNullOrWhiteSpace(normalizedPath) && Directory.Exists(normalizedPath);
        var isFile = !isDir && !string.IsNullOrWhiteSpace(normalizedPath) && File.Exists(normalizedPath);

        return new FileManagerPathStatus(
            State: "outside",
            Emblem: string.Empty,
            IsSyncRoot: false,
            FolderId: null,
            FolderName: null,
            RemoteId: null,
            IsFolder: isDir,
            IsPaused: false,
            CanSyncNow: false,
            CanOpenDrive: false,
            CanCopyLink: false,
            CanTogglePause: false,
            CanAddFolder: isDir,
            CanUpload: isFile,
            CanShowInApp: true,
            DriveUrl: null);
    }

    private void OnSyncFoldersChanged(object? sender, EventArgs e) => InvalidateCache();

    private void OnAccountChanged(object? sender, DriveAccount e) => InvalidateCache();

    private void OnSettingsChanged(object? sender, AppSettings e) => InvalidateCache();

    private void OnTransferUpdated(object? sender, TransferQueueItem item)
    {
        if (item.Status == TransferStatus.Completed)
        {
            InvalidateCache();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _syncService.SyncFoldersChanged -= OnSyncFoldersChanged;
        _syncService.AccountChanged -= OnAccountChanged;
        _syncService.TransferUpdated -= OnTransferUpdated;
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _refreshGate.Dispose();
    }

    private sealed record CachedSyncFolder(
        LocalSyncFolder Folder,
        string NormalizedLocalPath,
        string PrefixWithSeparator,
        Dictionary<string, TrackedFileEntry> EntriesByRelPath,
        HashSet<string> TrackedAncestorDirs);
}
