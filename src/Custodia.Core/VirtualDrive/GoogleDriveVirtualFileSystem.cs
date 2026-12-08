using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Sync;

namespace TundraDrive.Core.VirtualDrive;

public sealed class GoogleDriveVirtualFileSystem : IFuseOperations, IDisposable
{
    public const ulong RootIno = 1;
    public const ulong MyDriveIno = 2;
    public const ulong SharedIno = 3;
    public const ulong DotDirectoryIno = 4;
    public const ulong DotTrackerIgnoreIno = 5;
    public const ulong DotNomediaIno = 6;
    public const ulong SharedDrivesIno = 7;

    private const ulong FirstDynamicIno = 100;
    private const long DirectoryCacheTtlSeconds = 30;
    private const long MaxCacheBytes = 512L * 1024 * 1024;

    private static readonly DateTimeOffset RootCreatedFallback = DateTimeOffset.UtcNow;
    private static readonly byte[] DotDirectoryBytes = Encoding.UTF8.GetBytes("[Desktop Entry]\nIcon=custodia\n");

    private static readonly HashSet<string> ExportableWorkspaceMimes = new(StringComparer.OrdinalIgnoreCase)
    {
        "application/vnd.google-apps.document",
        "application/vnd.google-apps.spreadsheet",
        "application/vnd.google-apps.presentation",
        "application/vnd.google-apps.drawing"
    };

    private readonly IGoogleDriveClient _driveClient;
    private readonly IDriveSyncService _syncService;
    private readonly string _cacheDirectory;
    private readonly string _stagingDirectory;
    private readonly ILogger _logger;
    private readonly uint _uid;
    private readonly uint _gid;

    private readonly object _treeLock = new();
    private readonly ConcurrentDictionary<ulong, VirtualNode> _nodes = new();
    private readonly ConcurrentDictionary<string, ulong> _remoteKeyToIno = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<ulong, SemaphoreSlim> _dirLoadGates = new();
    private readonly ConcurrentDictionary<ulong, OpenHandle> _openHandles = new();
    private readonly ConcurrentDictionary<string, Task<string>> _inFlightDownloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _activeOps = new(StringComparer.Ordinal);

    private long _nextIno = (long)FirstDynamicIno;
    private long _nextHandle = 1;
    private bool _isEnglish;
    private int _disposed;

    public GoogleDriveVirtualFileSystem(
        IGoogleDriveClient driveClient,
        IDriveSyncService syncService,
        string cacheDirectory,
        string stagingDirectory,
        bool isEnglish,
        ILogger logger)
    {
        _driveClient = driveClient;
        _syncService = syncService;
        _cacheDirectory = cacheDirectory;
        _stagingDirectory = stagingDirectory;
        _isEnglish = isEnglish;
        _logger = logger;
        _uid = OperatingSystem.IsLinux() ? geteuid() : 1000u;
        _gid = OperatingSystem.IsLinux() ? getegid() : 1000u;

        Directory.CreateDirectory(_cacheDirectory);
        Directory.CreateDirectory(_stagingDirectory);
        InitializeFixedNodes();
    }

    public string MyDriveFolderName => _isEnglish ? "My Drive" : "Meu Drive";
    public string SharedFolderName => _isEnglish ? "Shared with me" : "Compartilhados comigo";
    public string SharedDrivesFolderName => _isEnglish ? "Shared drives" : "Drives compartilhados";

    public void SetLanguage(bool isEnglish)
    {
        lock (_treeLock)
        {
            if (_isEnglish == isEnglish)
            {
                return;
            }

            _isEnglish = isEnglish;
            if (_nodes.TryGetValue(RootIno, out var root))
            {
                root.ChildrenByName.Clear();
                if (_nodes.TryGetValue(MyDriveIno, out var myDrive))
                {
                    myDrive.Name = MyDriveFolderName;
                    root.ChildrenByName[myDrive.Name] = MyDriveIno;
                }

                if (_nodes.TryGetValue(SharedIno, out var shared))
                {
                    shared.Name = SharedFolderName;
                    root.ChildrenByName[shared.Name] = SharedIno;
                }

                if (_nodes.TryGetValue(SharedDrivesIno, out var sharedDrives))
                {
                    sharedDrives.Name = SharedDrivesFolderName;
                    root.ChildrenByName[sharedDrives.Name] = SharedDrivesIno;
                }

                root.ChildrenByName[".directory"] = DotDirectoryIno;
                root.ChildrenByName[".trackerignore"] = DotTrackerIgnoreIno;
                root.ChildrenByName[".nomedia"] = DotNomediaIno;
                root.ModifiedUtc = DateTimeOffset.UtcNow;
            }
        }
    }

    public void InvalidateCache(string? localPath = null, string? mountPath = null)
    {
        lock (_treeLock)
        {
            if (!string.IsNullOrWhiteSpace(localPath) &&
                !string.IsNullOrWhiteSpace(mountPath) &&
                TryResolveNodeUnsafe(mountPath, localPath, out var node) &&
                node is not null)
            {
                var target = node.IsFolder ? node : (_nodes.TryGetValue(node.ParentIno, out var p) ? p : null);
                if (target is not null)
                {
                    target.ChildrenLoadedAtUtc = DateTimeOffset.MinValue;
                    return;
                }
            }

            foreach (var entry in _nodes.Values)
            {
                if (entry.IsFolder && entry.Ino != RootIno)
                {
                    entry.ChildrenLoadedAtUtc = DateTimeOffset.MinValue;
                }
            }
        }
    }

    public bool TryResolvePath(string mountPath, string localPath, out VirtualDriveResolvedItem? item)
    {
        item = null;
        if (string.IsNullOrWhiteSpace(mountPath) || string.IsNullOrWhiteSpace(localPath))
        {
            return false;
        }

        var normalizedMount = FileManagerStatusResolver.NormalizeLocalPath(mountPath);
        var normalizedLocal = FileManagerStatusResolver.NormalizeLocalPath(localPath);
        if (string.IsNullOrEmpty(normalizedMount) || string.IsNullOrEmpty(normalizedLocal))
        {
            return false;
        }

        if (string.Equals(normalizedLocal, normalizedMount, StringComparison.Ordinal))
        {
            item = new VirtualDriveResolvedItem(
                RemoteId: "root",
                Name: "Custódia",
                IsFolder: true,
                IsReadOnly: true,
                IsVirtualRoot: true,
                IsSyncing: !_activeOps.IsEmpty,
                DriveUrl: "https://drive.google.com/drive/my-drive");
            return true;
        }

        var prefix = normalizedMount == "/" ? "/" : normalizedMount + Path.DirectorySeparatorChar;
        if (!normalizedLocal.StartsWith(prefix, StringComparison.Ordinal))
        {
            return false;
        }

        lock (_treeLock)
        {
            if (!TryResolveNodeUnsafe(normalizedMount, normalizedLocal, out var node) || node is null)
            {
                return false;
            }

            string? driveUrl = node.Ino switch
            {
                RootIno or MyDriveIno => "https://drive.google.com/drive/my-drive",
                SharedIno => "https://drive.google.com/drive/shared-with-me",
                _ => !string.IsNullOrWhiteSpace(node.WebViewLink)
                    ? node.WebViewLink
                    : FileManagerStatusResolver.BuildDriveUrl(node.RemoteId, node.IsFolder)
            };

            var isSyncing = (!string.IsNullOrEmpty(node.RemoteId) && _activeOps.ContainsKey(node.RemoteId)) ||
                            (node.IsFolder && !_activeOps.IsEmpty && node.Ino == RootIno);

            item = new VirtualDriveResolvedItem(
                RemoteId: node.RemoteId,
                Name: node.Name,
                IsFolder: node.IsFolder,
                IsReadOnly: node.IsReadOnly,
                IsVirtualRoot: false,
                IsSyncing: isSyncing,
                DriveUrl: driveUrl);
            return true;
        }
    }

    public ValueTask<(int Error, FuseAttr Attr)> GetAttrAsync(ulong nodeId, ulong fh, CancellationToken cancellationToken)
    {
        if (fh != 0 && _openHandles.TryGetValue(fh, out var handle) && _nodes.TryGetValue(nodeId, out var hNode))
        {
            lock (hNode.SyncRoot)
            {
                if (!string.IsNullOrWhiteSpace(handle.StagingPath) && File.Exists(handle.StagingPath))
                {
                    hNode.SizeBytes = (ulong)new FileInfo(handle.StagingPath).Length;
                }
            }
        }

        if (!_nodes.TryGetValue(nodeId, out var node))
        {
            return ValueTask.FromResult((FuseErrno.ENoEnt, default(FuseAttr)));
        }

        return ValueTask.FromResult((0, BuildAttr(node)));
    }

    public async ValueTask<(int Error, FuseAttr Attr)> SetAttrAsync(
        ulong nodeId,
        uint valid,
        ulong fh,
        ulong size,
        uint mode,
        long mtimeSeconds,
        CancellationToken cancellationToken)
    {
        if (!_nodes.TryGetValue(nodeId, out var node))
        {
            return (FuseErrno.ENoEnt, default);
        }

        if (node.IsReadOnly)
        {
            return (FuseErrno.ERofs, default);
        }

        if ((valid & FuseConstants.FAttrSize) != 0 && !node.IsFolder)
        {
            OpenHandle? handle = null;
            if (fh != 0)
            {
                _openHandles.TryGetValue(fh, out handle);
            }

            if (handle is not null)
            {
                await handle.IoGate.WaitAsync(cancellationToken);
                try
                {
                    await EnsureHandleStagingFileAsync(handle, node, truncate: size == 0, cancellationToken);
                    using (var fs = new FileStream(handle.StagingPath!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
                    {
                        fs.SetLength((long)size);
                    }

                    lock (node.SyncRoot)
                    {
                        node.SizeBytes = size;
                        node.ModifiedUtc = DateTimeOffset.UtcNow;
                    }

                    handle.IsDirty = true;
                }
                finally
                {
                    handle.IoGate.Release();
                }
            }
            else if (!string.IsNullOrWhiteSpace(node.StagingPath) && File.Exists(node.StagingPath))
            {
                using var fs = new FileStream(node.StagingPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
                fs.SetLength((long)size);
                lock (node.SyncRoot)
                {
                    node.SizeBytes = size;
                    node.ModifiedUtc = DateTimeOffset.UtcNow;
                }
            }
            else if (!string.IsNullOrEmpty(node.RemoteId))
            {
                var stagingDir = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(stagingDir);
                var stagingPath = Path.Combine(stagingDir, GetEffectiveUploadName(node));
                try
                {
                    if (size > 0)
                    {
                        var cached = await EnsureCachedFileAsync(node, cancellationToken);
                        File.Copy(cached, stagingPath, overwrite: true);
                    }

                    using (var fs = new FileStream(stagingPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
                    {
                        fs.SetLength((long)size);
                    }

                    if (!node.IsLocalTempOnly && _nodes.TryGetValue(node.ParentIno, out var parent))
                    {
                        await UploadNodeFromStagingAsync(node, parent, stagingPath, cancellationToken);
                    }
                }
                finally
                {
                    TryDeleteDirectory(stagingDir);
                }
            }
        }

        if ((valid & FuseConstants.FAttrMode) != 0)
        {
            lock (node.SyncRoot)
            {
                node.Permissions = mode & 0x0FFF;
            }
        }

        if ((valid & FuseConstants.FAttrMtime) != 0)
        {
            lock (node.SyncRoot)
            {
                node.ModifiedUtc = DateTimeOffset.FromUnixTimeSeconds(Math.Max(0, mtimeSeconds));
            }
        }
        else if ((valid & FuseConstants.FAttrMtimeNow) != 0)
        {
            lock (node.SyncRoot)
            {
                node.ModifiedUtc = DateTimeOffset.UtcNow;
            }
        }

        return (0, BuildAttr(node));
    }

    public async ValueTask<(int Error, ulong NodeId, ulong Generation, FuseAttr Attr)> LookupAsync(
        ulong parentNodeId,
        string name,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrEmpty(name))
        {
            return (FuseErrno.ENoEnt, 0, 0, default);
        }

        if (!_nodes.TryGetValue(parentNodeId, out var parent) || !parent.IsFolder)
        {
            return (FuseErrno.ENotDir, 0, 0, default);
        }

        if (parentNodeId != RootIno)
        {
            await EnsureChildrenLoadedAsync(parent, cancellationToken);
        }

        VirtualNode? child = null;
        lock (_treeLock)
        {
            if (parent.ChildrenByName.TryGetValue(name, out var childIno))
            {
                _nodes.TryGetValue(childIno, out child);
            }
        }

        if (child is null)
        {
            return (FuseErrno.ENoEnt, 0, 0, default);
        }

        return (0, child.Ino, child.Generation, BuildAttr(child));
    }

    public async ValueTask<(int Error, ulong Fh, uint OpenFlags)> OpenDirAsync(
        ulong nodeId,
        uint flags,
        CancellationToken cancellationToken)
    {
        if (!_nodes.TryGetValue(nodeId, out var node) || !node.IsFolder)
        {
            return (FuseErrno.ENotDir, 0, 0);
        }

        if (nodeId != RootIno)
        {
            await EnsureChildrenLoadedAsync(node, cancellationToken);
        }

        var fh = (ulong)Interlocked.Increment(ref _nextHandle);
        return (0, fh, 0);
    }

    public async ValueTask<(int Error, IReadOnlyList<FuseDirEntry> Entries)> ReadDirAsync(
        ulong nodeId,
        ulong fh,
        CancellationToken cancellationToken)
    {
        if (!_nodes.TryGetValue(nodeId, out var node) || !node.IsFolder)
        {
            return (FuseErrno.ENotDir, []);
        }

        if (nodeId != RootIno)
        {
            await EnsureChildrenLoadedAsync(node, cancellationToken);
        }

        var entries = new List<FuseDirEntry>
        {
            new(node.Ino, FuseConstants.DtDir, "."),
            new(node.ParentIno == 0 ? node.Ino : node.ParentIno, FuseConstants.DtDir, "..")
        };

        lock (_treeLock)
        {
            foreach (var (childName, childIno) in node.ChildrenByName)
            {
                if (_nodes.TryGetValue(childIno, out var child))
                {
                    entries.Add(new FuseDirEntry(
                        child.Ino,
                        child.IsFolder ? FuseConstants.DtDir : FuseConstants.DtReg,
                        childName));
                }
            }
        }

        return (0, entries);
    }

    public ValueTask<int> ReleaseDirAsync(ulong nodeId, ulong fh, CancellationToken cancellationToken) =>
        ValueTask.FromResult(0);

    public async ValueTask<(int Error, ulong Fh, uint OpenFlags)> OpenAsync(
        ulong nodeId,
        uint flags,
        CancellationToken cancellationToken)
    {
        if (!_nodes.TryGetValue(nodeId, out var node))
        {
            return (FuseErrno.ENoEnt, 0, 0);
        }

        if (node.IsFolder)
        {
            return (FuseErrno.EIsDir, 0, 0);
        }

        var accessMode = flags & FuseConstants.OAccMode;
        var wantsWrite = accessMode == FuseConstants.OWrOnly || accessMode == FuseConstants.ORdWr ||
                         (flags & FuseConstants.OTrunc) != 0 || (flags & FuseConstants.OAppend) != 0;

        if (wantsWrite && node.IsReadOnly)
        {
            return (FuseErrno.ERofs, 0, 0);
        }

        var fh = (ulong)Interlocked.Increment(ref _nextHandle);
        var handle = new OpenHandle(fh, nodeId, flags, wantsWrite);

        if (wantsWrite)
        {
            await handle.IoGate.WaitAsync(cancellationToken);
            try
            {
                var truncate = (flags & FuseConstants.OTrunc) != 0;
                await EnsureHandleStagingFileAsync(handle, node, truncate, cancellationToken);
                if (truncate)
                {
                    lock (node.SyncRoot)
                    {
                        node.SizeBytes = 0;
                        node.ModifiedUtc = DateTimeOffset.UtcNow;
                    }
                    handle.IsDirty = true;
                }
            }
            finally
            {
                handle.IoGate.Release();
            }
        }

        _openHandles[fh] = handle;

        uint openFlags = 0;
        if (node.IsExportableWorkspaceDoc && node.SizeBytes == 0)
        {
            openFlags |= FuseConstants.FOpenDirectIo;
        }

        return (0, fh, openFlags);
    }

    public async ValueTask<(int Error, int BytesRead)> ReadAsync(
        ulong nodeId,
        ulong fh,
        long offset,
        int size,
        byte[] destBuffer,
        int destOffset,
        CancellationToken cancellationToken)
    {
        if (size <= 0 || offset < 0)
        {
            return (0, 0);
        }

        if (!_nodes.TryGetValue(nodeId, out var node))
        {
            return (FuseErrno.ENoEnt, 0);
        }

        if (node.IsFolder)
        {
            return (FuseErrno.EIsDir, 0);
        }

        if (node.InlineBytes is { } inlineBytes)
        {
            if (offset >= inlineBytes.Length)
            {
                return (0, 0);
            }

            var available = Math.Min(size, inlineBytes.Length - (int)offset);
            Buffer.BlockCopy(inlineBytes, (int)offset, destBuffer, destOffset, available);
            return (0, available);
        }

        if (fh != 0 &&
            _openHandles.TryGetValue(fh, out var handle) &&
            !string.IsNullOrWhiteSpace(handle.StagingPath) &&
            File.Exists(handle.StagingPath))
        {
            await handle.IoGate.WaitAsync(cancellationToken);
            try
            {
                var read = ReadFromLocalFile(handle.StagingPath, offset, size, destBuffer, destOffset);
                return (0, read);
            }
            finally
            {
                handle.IoGate.Release();
            }
        }

        if (!string.IsNullOrWhiteSpace(node.StagingPath) && File.Exists(node.StagingPath))
        {
            var read = ReadFromLocalFile(node.StagingPath, offset, size, destBuffer, destOffset);
            return (0, read);
        }

        if (string.IsNullOrWhiteSpace(node.RemoteId))
        {
            return (0, 0);
        }

        try
        {
            var cachePath = await EnsureCachedFileAsync(node, cancellationToken);
            var read = ReadFromLocalFile(cachePath, offset, size, destBuffer, destOffset);
            return (0, read);
        }
        catch (OperationCanceledException)
        {
            return (FuseErrno.EIo, 0);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to read remote virtual drive file '{Name}' ({RemoteId}).", node.Name, node.RemoteId);
            return (FuseErrno.EIo, 0);
        }
    }

    public ValueTask<(int Error, ulong NodeId, ulong Generation, FuseAttr Attr, ulong Fh, uint OpenFlags)> CreateAsync(
        ulong parentNodeId,
        string name,
        uint mode,
        uint flags,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/'))
        {
            return ValueTask.FromResult((FuseErrno.EInval, 0ul, 0ul, default(FuseAttr), 0ul, 0u));
        }

        if (!_nodes.TryGetValue(parentNodeId, out var parent) || !parent.IsFolder)
        {
            return ValueTask.FromResult((FuseErrno.ENotDir, 0ul, 0ul, default(FuseAttr), 0ul, 0u));
        }

        if (parent.IsReadOnly)
        {
            return ValueTask.FromResult((FuseErrno.ERofs, 0ul, 0ul, default(FuseAttr), 0ul, 0u));
        }

        var stagingDir = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        var stagingPath = Path.Combine(stagingDir, SanitizeFileName(name));
        using (File.Create(stagingPath))
        {
        }

        var now = DateTimeOffset.UtcNow;
        var ino = (ulong)Interlocked.Increment(ref _nextIno);
        var isTemp = IsAtomicTempName(name);
        var node = new VirtualNode
        {
            Ino = ino,
            ParentIno = parentNodeId,
            Generation = 1,
            RemoteId = string.Empty,
            RemoteName = name,
            Name = name,
            MimeType = MimeTypeHelper.GetMimeTypeFromFilePath(name),
            IsFolder = false,
            IsReadOnly = false,
            SizeBytes = 0,
            ModifiedUtc = now,
            Permissions = mode == 0 ? 0b110_100_100u : (mode & 0x0FFF),
            IsLocalTempOnly = isTemp,
            StagingDir = stagingDir,
            StagingPath = stagingPath
        };

        lock (_treeLock)
        {
            if (parent.ChildrenByName.TryGetValue(name, out var existingIno) &&
                _nodes.TryGetValue(existingIno, out var existingNode))
            {
                TryDeleteDirectory(stagingDir);
                if (existingNode.IsFolder)
                {
                    return ValueTask.FromResult((FuseErrno.EIsDir, 0ul, 0ul, default(FuseAttr), 0ul, 0u));
                }

                var existFh = (ulong)Interlocked.Increment(ref _nextHandle);
                var existHandle = new OpenHandle(existFh, existingNode.Ino, flags, isWritable: true);
                _openHandles[existFh] = existHandle;
                return ValueTask.FromResult((0, existingNode.Ino, existingNode.Generation, BuildAttr(existingNode), existFh, 0u));
            }

            _nodes[ino] = node;
            parent.ChildrenByName[name] = ino;
            parent.ModifiedUtc = now;
        }

        var fh = (ulong)Interlocked.Increment(ref _nextHandle);
        var handle = new OpenHandle(fh, ino, flags, isWritable: true)
        {
            StagingDir = stagingDir,
            StagingPath = stagingPath,
            IsDirty = true
        };
        _openHandles[fh] = handle;

        return ValueTask.FromResult((0, ino, node.Generation, BuildAttr(node), fh, 0u));
    }

    public async ValueTask<(int Error, int BytesWritten)> WriteAsync(
        ulong nodeId,
        ulong fh,
        long offset,
        ReadOnlyMemory<byte> data,
        CancellationToken cancellationToken)
    {
        if (!_nodes.TryGetValue(nodeId, out var node))
        {
            return (FuseErrno.ENoEnt, 0);
        }

        if (node.IsFolder)
        {
            return (FuseErrno.EIsDir, 0);
        }

        if (node.IsReadOnly)
        {
            return (FuseErrno.ERofs, 0);
        }

        OpenHandle? handle = null;
        if (fh != 0)
        {
            _openHandles.TryGetValue(fh, out handle);
        }

        if (handle is null)
        {
            return (FuseErrno.EBadf, 0);
        }

        await handle.IoGate.WaitAsync(cancellationToken);
        try
        {
            await EnsureHandleStagingFileAsync(handle, node, truncate: false, cancellationToken);
            using var sfh = File.OpenHandle(handle.StagingPath!, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
            var effectiveOffset = (handle.Flags & FuseConstants.OAppend) != 0
                ? RandomAccess.GetLength(sfh)
                : Math.Max(0L, offset);
            await RandomAccess.WriteAsync(sfh, data, effectiveOffset, cancellationToken);
            var newLength = RandomAccess.GetLength(sfh);

            lock (node.SyncRoot)
            {
                node.SizeBytes = (ulong)Math.Max(0L, newLength);
                node.ModifiedUtc = DateTimeOffset.UtcNow;
                node.StagingPath = handle.StagingPath;
                if (!string.IsNullOrEmpty(handle.StagingDir))
                {
                    node.StagingDir = handle.StagingDir;
                }
            }

            handle.IsDirty = true;
            return (0, data.Length);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FUSE write failed for '{Name}'.", node.Name);
            return (FuseErrno.EIo, 0);
        }
        finally
        {
            handle.IoGate.Release();
        }
    }

    public async ValueTask<int> FlushAsync(ulong nodeId, ulong fh, CancellationToken cancellationToken)
    {
        if (fh == 0 || !_openHandles.TryGetValue(fh, out var handle))
        {
            return 0;
        }

        if (!_nodes.TryGetValue(nodeId, out var node))
        {
            return 0;
        }

        return await CommitHandleIfDirtyAsync(handle, node, cancellationToken);
    }

    public async ValueTask<int> ReleaseAsync(ulong nodeId, ulong fh, uint flags, CancellationToken cancellationToken)
    {
        if (fh == 0 || !_openHandles.TryRemove(fh, out var handle))
        {
            return 0;
        }

        var result = 0;
        if (_nodes.TryGetValue(nodeId, out var node))
        {
            result = await CommitHandleIfDirtyAsync(handle, node, cancellationToken);
            if (!node.IsLocalTempOnly &&
                !string.IsNullOrWhiteSpace(handle.StagingDir) &&
                !_openHandles.Values.Any(h => h.NodeId == nodeId))
            {
                lock (node.SyncRoot)
                {
                    if (string.Equals(node.StagingDir, handle.StagingDir, StringComparison.Ordinal))
                    {
                        node.StagingPath = null;
                        node.StagingDir = null;
                    }
                }
                TryDeleteDirectory(handle.StagingDir);
            }
        }
        else if (!string.IsNullOrWhiteSpace(handle.StagingDir))
        {
            TryDeleteDirectory(handle.StagingDir);
        }

        handle.IoGate.Dispose();
        return result;
    }

    public async ValueTask<(int Error, ulong NodeId, ulong Generation, FuseAttr Attr)> MkDirAsync(
        ulong parentNodeId,
        string name,
        uint mode,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Contains('/'))
        {
            return (FuseErrno.EInval, 0, 0, default);
        }

        if (!_nodes.TryGetValue(parentNodeId, out var parent) || !parent.IsFolder)
        {
            return (FuseErrno.ENotDir, 0, 0, default);
        }

        if (parent.IsReadOnly)
        {
            return (FuseErrno.ERofs, 0, 0, default);
        }

        await EnsureChildrenLoadedAsync(parent, cancellationToken);
        lock (_treeLock)
        {
            if (parent.ChildrenByName.ContainsKey(name))
            {
                return (FuseErrno.EExist, 0, 0, default);
            }
        }

        try
        {
            var created = await _driveClient.CreateFolderAsync(name, parent.RemoteId, cancellationToken);
            var newNode = UpsertRemoteNode(parent, created, isReadOnlyBranch: parent.IsReadOnly, forcedDisplayName: name);
            return (0, newNode.Ino, newNode.Generation, BuildAttr(newNode));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FUSE mkdir failed for '{Name}' under '{ParentId}'.", name, parent.RemoteId);
            return (FuseErrno.EIo, 0, 0, default);
        }
    }

    public async ValueTask<int> UnlinkAsync(ulong parentNodeId, string name, CancellationToken cancellationToken)
    {
        if (!_nodes.TryGetValue(parentNodeId, out var parent) || !parent.IsFolder)
        {
            return FuseErrno.ENotDir;
        }

        if (parent.IsReadOnly)
        {
            return FuseErrno.ERofs;
        }

        VirtualNode? target;
        lock (_treeLock)
        {
            if (!parent.ChildrenByName.TryGetValue(name, out var targetIno) ||
                !_nodes.TryGetValue(targetIno, out target))
            {
                return FuseErrno.ENoEnt;
            }
        }

        if (target.IsFolder)
        {
            return FuseErrno.EIsDir;
        }

        try
        {
            if (!target.IsLocalTempOnly && !string.IsNullOrEmpty(target.RemoteId))
            {
                await _driveClient.TrashFileAsync(target.RemoteId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FUSE unlink failed for '{Name}'.", name);
            return FuseErrno.EIo;
        }

        RemoveChildFromTree(parent, name, target);
        return 0;
    }

    public async ValueTask<int> RmDirAsync(ulong parentNodeId, string name, CancellationToken cancellationToken)
    {
        if (!_nodes.TryGetValue(parentNodeId, out var parent) || !parent.IsFolder)
        {
            return FuseErrno.ENotDir;
        }

        if (parent.IsReadOnly)
        {
            return FuseErrno.ERofs;
        }

        VirtualNode? target;
        lock (_treeLock)
        {
            if (!parent.ChildrenByName.TryGetValue(name, out var targetIno) ||
                !_nodes.TryGetValue(targetIno, out target))
            {
                return FuseErrno.ENoEnt;
            }
        }

        if (!target.IsFolder)
        {
            return FuseErrno.ENotDir;
        }

        await EnsureChildrenLoadedAsync(target, cancellationToken);
        lock (_treeLock)
        {
            if (target.ChildrenByName.Count > 0)
            {
                return FuseErrno.ENotEmpty;
            }
        }

        try
        {
            if (!string.IsNullOrEmpty(target.RemoteId))
            {
                await _driveClient.TrashFileAsync(target.RemoteId, cancellationToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FUSE rmdir failed for '{Name}'.", name);
            return FuseErrno.EIo;
        }

        RemoveChildFromTree(parent, name, target);
        return 0;
    }

    public async ValueTask<int> RenameAsync(
        ulong parentNodeId,
        string oldName,
        ulong newParentNodeId,
        string newName,
        uint flags,
        CancellationToken cancellationToken)
    {
        if (flags != 0 && (flags & ~FuseConstants.RenameNoReplace) != 0)
        {
            return FuseErrno.EInval;
        }

        if (!_nodes.TryGetValue(parentNodeId, out var oldParent) || !oldParent.IsFolder ||
            !_nodes.TryGetValue(newParentNodeId, out var newParent) || !newParent.IsFolder)
        {
            return FuseErrno.ENotDir;
        }

        if (oldParent.IsReadOnly || newParent.IsReadOnly)
        {
            return FuseErrno.ERofs;
        }

        await EnsureChildrenLoadedAsync(oldParent, cancellationToken);
        await EnsureChildrenLoadedAsync(newParent, cancellationToken);

        VirtualNode? source;
        VirtualNode? existingTarget;
        lock (_treeLock)
        {
            if (!oldParent.ChildrenByName.TryGetValue(oldName, out var srcIno) ||
                !_nodes.TryGetValue(srcIno, out source))
            {
                return FuseErrno.ENoEnt;
            }

            existingTarget = newParent.ChildrenByName.TryGetValue(newName, out var dstIno) &&
                             _nodes.TryGetValue(dstIno, out var dstNode)
                ? dstNode
                : null;
        }

        if (existingTarget is not null && (flags & FuseConstants.RenameNoReplace) != 0)
        {
            return FuseErrno.EExist;
        }

        if (existingTarget is not null && existingTarget.IsFolder != source.IsFolder)
        {
            return existingTarget.IsFolder ? FuseErrno.EIsDir : FuseErrno.ENotDir;
        }

        // Case 1: Atomic rename of a local staging temp file (e.g., .goutputstream-XYZ -> doc.txt)
        if (source.IsLocalTempOnly && !string.IsNullOrWhiteSpace(source.StagingPath) && File.Exists(source.StagingPath))
        {
            if (IsAtomicTempName(newName))
            {
                MoveStagingEntryInTree(oldParent, oldName, newParent, newName, source, existingTarget);
                return 0;
            }

            var targetStagingDir = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(targetStagingDir);
            var targetStagingFile = Path.Combine(targetStagingDir, SanitizeFileName(newName));

            try
            {
                File.Move(source.StagingPath, targetStagingFile, overwrite: true);
                var existingRemoteId = existingTarget is not null && !existingTarget.IsLocalTempOnly && !string.IsNullOrEmpty(existingTarget.RemoteId)
                    ? existingTarget.RemoteId
                    : null;

                var opKey = existingRemoteId ?? targetStagingFile;
                _activeOps[opKey] = 1;
                RemoteDriveNode uploaded;
                try
                {
                    uploaded = await _driveClient.UploadFileAsync(
                        targetStagingFile,
                        newParent.RemoteId,
                        existingRemoteFileId: existingRemoteId,
                        cancellationToken: cancellationToken);
                }
                finally
                {
                    _activeOps.TryRemove(opKey, out _);
                }

                CacheStagingFile(targetStagingFile, uploaded);

                lock (_treeLock)
                {
                    oldParent.ChildrenByName.Remove(oldName);
                    if (existingTarget is not null)
                    {
                        existingTarget.RemoteId = uploaded.Id;
                        existingTarget.RemoteName = uploaded.Name;
                        existingTarget.Name = newName;
                        existingTarget.SizeBytes = (ulong)Math.Max(0L, uploaded.SizeBytes);
                        existingTarget.ModifiedUtc = uploaded.ModifiedTimeUtc;
                        existingTarget.WebViewLink = uploaded.WebViewLink;
                        existingTarget.IsLocalTempOnly = false;
                        existingTarget.StagingPath = null;
                        existingTarget.StagingDir = null;
                        newParent.ChildrenByName[newName] = existingTarget.Ino;
                        _nodes.TryRemove(source.Ino, out _);
                    }
                    else
                    {
                        source.ParentIno = newParent.Ino;
                        source.RemoteId = uploaded.Id;
                        source.RemoteName = uploaded.Name;
                        source.Name = newName;
                        source.MimeType = uploaded.MimeType;
                        source.SizeBytes = (ulong)Math.Max(0L, uploaded.SizeBytes);
                        source.ModifiedUtc = uploaded.ModifiedTimeUtc;
                        source.WebViewLink = uploaded.WebViewLink;
                        source.IsLocalTempOnly = false;
                        source.StagingPath = null;
                        source.StagingDir = null;
                        newParent.ChildrenByName[newName] = source.Ino;
                        _remoteKeyToIno[BuildRemoteKey(isShared: false, uploaded.Id)] = source.Ino;
                    }
                }

                if (!string.IsNullOrWhiteSpace(source.StagingDir))
                {
                    TryDeleteDirectory(source.StagingDir);
                }
                return 0;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "FUSE atomic staging rename failed ({Old} -> {New}).", oldName, newName);
                return FuseErrno.EIo;
            }
            finally
            {
                TryDeleteDirectory(targetStagingDir);
            }
        }

        // Case 2: Renaming a remote file to .fuse_hidden* during open-file delete
        if (IsFuseHiddenName(newName) && !string.IsNullOrEmpty(source.RemoteId))
        {
            try
            {
                await _driveClient.TrashFileAsync(source.RemoteId, cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Failed to trash file before .fuse_hidden rename.");
            }

            source.IsLocalTempOnly = true;
            source.RemoteId = string.Empty;
            MoveStagingEntryInTree(oldParent, oldName, newParent, newName, source, existingTarget);
            return 0;
        }

        // Case 3: Standard Google Drive rename/move
        if (string.IsNullOrEmpty(source.RemoteId))
        {
            return FuseErrno.ENoEnt;
        }

        try
        {
            if (existingTarget is not null && !string.IsNullOrEmpty(existingTarget.RemoteId))
            {
                if (existingTarget.IsFolder)
                {
                    return FuseErrno.EExist;
                }

                await _driveClient.TrashFileAsync(existingTarget.RemoteId, cancellationToken);
                RemoveChildFromTree(newParent, newName, existingTarget);
            }

            var destinationParentId = oldParent.Ino != newParent.Ino ? newParent.RemoteId : null;
            var destinationName = !string.Equals(oldName, newName, StringComparison.Ordinal) ? newName : null;
            var moved = await _driveClient.MoveFileAsync(
                source.RemoteId,
                destinationParentId,
                destinationName,
                cancellationToken);

            lock (_treeLock)
            {
                oldParent.ChildrenByName.Remove(oldName);
                source.ParentIno = newParent.Ino;
                source.RemoteName = moved.Name;
                source.Name = newName;
                source.ModifiedUtc = moved.ModifiedTimeUtc;
                source.WebViewLink = moved.WebViewLink;
                newParent.ChildrenByName[newName] = source.Ino;
                oldParent.ModifiedUtc = DateTimeOffset.UtcNow;
                newParent.ModifiedUtc = DateTimeOffset.UtcNow;
            }

            return 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FUSE rename failed ({Old} -> {New}).", oldName, newName);
            return FuseErrno.EIo;
        }
    }

    public ValueTask<(int Error, ulong TotalBlocks, ulong FreeBlocks, ulong AvailBlocks, uint BlockSize)> StatFsAsync(
        CancellationToken cancellationToken)
    {
        const uint blockSize = 4096;
        var quota = _syncService.CurrentAccount.Quota;
        var limit = quota.LimitBytes > 0 ? quota.LimitBytes : 15L * 1024 * 1024 * 1024;
        var used = Math.Clamp(quota.UsageBytes, 0L, limit);
        var free = Math.Max(0L, limit - used);

        var totalBlocks = (ulong)(limit / blockSize);
        var freeBlocks = (ulong)(free / blockSize);
        return ValueTask.FromResult((0, totalBlocks, freeBlocks, freeBlocks, blockSize));
    }

    public void Forget(ulong nodeId, ulong nlookup)
    {
        // Fixed and cached tree nodes stay indexed until TTL refresh or unmount.
    }

    private void InitializeFixedNodes()
    {
        var now = RootCreatedFallback;

        var root = new VirtualNode
        {
            Ino = RootIno,
            ParentIno = RootIno,
            Generation = 1,
            RemoteId = "virtual-root",
            RemoteName = "Custódia",
            Name = "Custódia",
            IsFolder = true,
            IsReadOnly = true,
            Permissions = 0b101_101_101,
            ModifiedUtc = now
        };

        var myDrive = new VirtualNode
        {
            Ino = MyDriveIno,
            ParentIno = RootIno,
            Generation = 1,
            RemoteId = "root",
            RemoteName = MyDriveFolderName,
            Name = MyDriveFolderName,
            IsFolder = true,
            IsReadOnly = false,
            Permissions = 0b111_101_101,
            ModifiedUtc = now
        };

        var shared = new VirtualNode
        {
            Ino = SharedIno,
            ParentIno = RootIno,
            Generation = 1,
            RemoteId = "shared-with-me",
            RemoteName = SharedFolderName,
            Name = SharedFolderName,
            IsFolder = true,
            IsReadOnly = true,
            Permissions = 0b101_101_101,
            ModifiedUtc = now
        };

        var dotDirectory = new VirtualNode
        {
            Ino = DotDirectoryIno,
            ParentIno = RootIno,
            Generation = 1,
            RemoteId = "dot-directory",
            RemoteName = ".directory",
            Name = ".directory",
            IsFolder = false,
            IsReadOnly = true,
            Permissions = 0b100_100_100,
            SizeBytes = (ulong)DotDirectoryBytes.Length,
            InlineBytes = DotDirectoryBytes,
            ModifiedUtc = now
        };

        // Prevent GNOME Tracker / localsearch-3 from recursively indexing FUSE virtual files.
        var dotTrackerIgnore = new VirtualNode
        {
            Ino = DotTrackerIgnoreIno,
            ParentIno = RootIno,
            Generation = 1,
            RemoteId = "dot-trackerignore",
            RemoteName = ".trackerignore",
            Name = ".trackerignore",
            IsFolder = false,
            IsReadOnly = true,
            Permissions = 0b100_100_100,
            SizeBytes = 0,
            InlineBytes = [],
            ModifiedUtc = now
        };

        var dotNomedia = new VirtualNode
        {
            Ino = DotNomediaIno,
            ParentIno = RootIno,
            Generation = 1,
            RemoteId = "dot-nomedia",
            RemoteName = ".nomedia",
            Name = ".nomedia",
            IsFolder = false,
            IsReadOnly = true,
            Permissions = 0b100_100_100,
            SizeBytes = 0,
            InlineBytes = [],
            ModifiedUtc = now
        };

        var sharedDrives = new VirtualNode
        {
            Ino = SharedDrivesIno,
            ParentIno = RootIno,
            Generation = 1,
            RemoteId = "shared-drives",
            RemoteName = SharedDrivesFolderName,
            Name = SharedDrivesFolderName,
            IsFolder = true,
            IsReadOnly = true,
            Permissions = 0b101_101_101,
            ModifiedUtc = now
        };

        root.ChildrenByName[myDrive.Name] = MyDriveIno;
        root.ChildrenByName[shared.Name] = SharedIno;
        root.ChildrenByName[sharedDrives.Name] = SharedDrivesIno;
        root.ChildrenByName[".directory"] = DotDirectoryIno;
        root.ChildrenByName[".trackerignore"] = DotTrackerIgnoreIno;
        root.ChildrenByName[".nomedia"] = DotNomediaIno;

        _nodes[RootIno] = root;
        _nodes[MyDriveIno] = myDrive;
        _nodes[SharedIno] = shared;
        _nodes[SharedDrivesIno] = sharedDrives;
        _nodes[DotDirectoryIno] = dotDirectory;
        _nodes[DotTrackerIgnoreIno] = dotTrackerIgnore;
        _nodes[DotNomediaIno] = dotNomedia;
        _remoteKeyToIno[BuildRemoteKey(isShared: false, "root")] = MyDriveIno;
        _remoteKeyToIno[BuildRemoteKey(isShared: true, "shared-with-me")] = SharedIno;
        _remoteKeyToIno[BuildRemoteKey(isShared: false, "shared-drives")] = SharedDrivesIno;
    }

    private async Task EnsureChildrenLoadedAsync(VirtualNode parent, CancellationToken cancellationToken)
    {
        if (parent.Ino == RootIno || !parent.IsFolder)
        {
            return;
        }

        if ((DateTimeOffset.UtcNow - parent.ChildrenLoadedAtUtc).TotalSeconds < DirectoryCacheTtlSeconds)
        {
            return;
        }

        var gate = _dirLoadGates.GetOrAdd(parent.Ino, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            if ((DateTimeOffset.UtcNow - parent.ChildrenLoadedAtUtc).TotalSeconds < DirectoryCacheTtlSeconds)
            {
                return;
            }

            if (!_driveClient.IsConnected)
            {
                return;
            }

            IReadOnlyList<RemoteDriveNode> remoteChildren;
            if (parent.Ino == SharedIno)
            {
                remoteChildren = await _driveClient.ListSharedWithMeAsync(200, cancellationToken);
            }
            else if (parent.Ino == SharedDrivesIno)
            {
                var drives = await _driveClient.ListSharedDrivesAsync(cancellationToken);
                remoteChildren = drives.Select(d => new RemoteDriveNode
                {
                    Id = d.Id,
                    Name = d.Name,
                    MimeType = MimeTypeHelper.GoogleFolderMimeType,
                    IsFolder = true,
                    ModifiedTimeUtc = d.CreatedTimeUtc ?? DateTimeOffset.UtcNow
                }).ToList();
            }
            else
            {
                remoteChildren = await _driveClient.ListChildrenAsync(parent.RemoteId, foldersOnly: false, cancellationToken);
            }

            // Shared Drives root is read-only (cannot mkdir new Team Drives), while folders inside each Shared Drive remain writable.
            var isReadOnlyBranch = parent.Ino == SharedIno || (parent.IsReadOnly && parent.Ino != SharedDrivesIno);

            lock (_treeLock)
            {
                // Preserve local staging temp files (.goutputstream-*, .fuse_hidden*, or dirty new files)
                var preservedTemps = new List<VirtualNode>();
                foreach (var oldChildIno in parent.ChildrenByName.Values)
                {
                    if (_nodes.TryGetValue(oldChildIno, out var oldChild) &&
                        (oldChild.IsLocalTempOnly || (!string.IsNullOrWhiteSpace(oldChild.StagingPath) && string.IsNullOrEmpty(oldChild.RemoteId))))
                    {
                        preservedTemps.Add(oldChild);
                    }
                }

                parent.ChildrenByName.Clear();
                foreach (var tempNode in preservedTemps)
                {
                    parent.ChildrenByName[tempNode.Name] = tempNode.Ino;
                }

                var usedNames = new HashSet<string>(parent.ChildrenByName.Keys, StringComparer.Ordinal);
                foreach (var remote in remoteChildren)
                {
                    if (remote.Trashed || string.IsNullOrWhiteSpace(remote.Id))
                    {
                        continue;
                    }

                    var baseDisplayName = ComputeBaseDisplayName(remote);
                    var uniqueName = MakeUniqueName(baseDisplayName, usedNames);
                    usedNames.Add(uniqueName);
                    UpsertRemoteNodeUnsafe(parent, remote, isReadOnlyBranch, uniqueName);
                }

                parent.ChildrenLoadedAtUtc = DateTimeOffset.UtcNow;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not list virtual drive folder '{FolderName}' ({RemoteId}).", parent.Name, parent.RemoteId);
        }
        finally
        {
            gate.Release();
        }
    }

    private VirtualNode UpsertRemoteNode(
        VirtualNode parent,
        RemoteDriveNode remote,
        bool isReadOnlyBranch,
        string forcedDisplayName)
    {
        lock (_treeLock)
        {
            return UpsertRemoteNodeUnsafe(parent, remote, isReadOnlyBranch, forcedDisplayName);
        }
    }

    private VirtualNode UpsertRemoteNodeUnsafe(
        VirtualNode parent,
        RemoteDriveNode remote,
        bool isReadOnlyBranch,
        string displayName)
    {
        var remoteKey = BuildRemoteKey(isReadOnlyBranch, remote.Id);
        VirtualNode node;
        if (_remoteKeyToIno.TryGetValue(remoteKey, out var existingIno) &&
            _nodes.TryGetValue(existingIno, out var existingNode))
        {
            node = existingNode;
        }
        else
        {
            var newIno = (ulong)Interlocked.Increment(ref _nextIno);
            node = new VirtualNode
            {
                Ino = newIno,
                Generation = 1,
                RemoteId = remote.Id
            };
            _nodes[newIno] = node;
            _remoteKeyToIno[remoteKey] = newIno;
        }

        var isExportable = remote.IsGoogleWorkspaceDoc && ExportableWorkspaceMimes.Contains(remote.MimeType);
        var isDesktopShortcut = remote.IsGoogleWorkspaceDoc && !isExportable;

        byte[]? shortcutBytes = null;
        if (isDesktopShortcut)
        {
            var url = !string.IsNullOrWhiteSpace(remote.WebViewLink)
                ? remote.WebViewLink
                : $"https://drive.google.com/file/d/{Uri.EscapeDataString(remote.Id)}/view";
            var cleanTitle = SanitizeFileName(remote.Name);
            var desktopText = $"[Desktop Entry]\nType=Link\nName={cleanTitle}\nURL={url}\nIcon=custodia\n";
            shortcutBytes = Encoding.UTF8.GetBytes(desktopText);
        }

        node.ParentIno = parent.Ino;
        node.RemoteName = remote.Name;
        node.Name = displayName;
        node.MimeType = remote.MimeType;
        node.IsFolder = remote.IsFolder;
        node.IsGoogleWorkspaceDoc = remote.IsGoogleWorkspaceDoc;
        node.IsExportableWorkspaceDoc = isExportable;
        node.IsDesktopShortcut = isDesktopShortcut;
        node.InlineBytes = shortcutBytes;
        node.WebViewLink = remote.WebViewLink;
        node.IsReadOnly = isReadOnlyBranch || remote.IsGoogleWorkspaceDoc;
        node.Permissions = remote.IsFolder
            ? (node.IsReadOnly ? 0b101_101_101u : 0b111_101_101u)
            : (node.IsReadOnly ? 0b100_100_100u : 0b110_100_100u);
        node.ModifiedUtc = remote.ModifiedTimeUtc == default ? DateTimeOffset.UtcNow : remote.ModifiedTimeUtc;

        if (isDesktopShortcut && shortcutBytes is not null)
        {
            node.SizeBytes = (ulong)shortcutBytes.Length;
        }
        else if (isExportable)
        {
            var cachedExport = BuildCachePath(remote.Id, node.ModifiedUtc);
            node.SizeBytes = File.Exists(cachedExport) ? (ulong)new FileInfo(cachedExport).Length : 0ul;
        }
        else
        {
            node.SizeBytes = (ulong)Math.Max(0L, remote.SizeBytes);
        }

        parent.ChildrenByName[displayName] = node.Ino;
        return node;
    }

    private Task<string> EnsureCachedFileAsync(VirtualNode node, CancellationToken cancellationToken)
    {
        var cachePath = BuildCachePath(node.RemoteId, node.ModifiedUtc);
        if (File.Exists(cachePath))
        {
            try
            {
                File.SetLastAccessTimeUtc(cachePath, DateTime.UtcNow);
            }
            catch
            {
            }

            if (node.IsExportableWorkspaceDoc)
            {
                lock (node.SyncRoot)
                {
                    node.SizeBytes = (ulong)new FileInfo(cachePath).Length;
                }
            }
            return Task.FromResult(cachePath);
        }

        var task = _inFlightDownloads.GetOrAdd(cachePath, _ => DownloadOrExportToCacheAsync(node, cachePath));
        return task.WaitAsync(cancellationToken);
    }

    private async Task<string> DownloadOrExportToCacheAsync(VirtualNode node, string cachePath)
    {
        _activeOps[node.RemoteId] = 1;
        try
        {
            if (File.Exists(cachePath))
            {
                return cachePath;
            }

            Directory.CreateDirectory(_cacheDirectory);
            if (node.IsExportableWorkspaceDoc)
            {
                await _driveClient.ExportFileAsync(node.RemoteId, "application/pdf", cachePath, cancellationToken: CancellationToken.None);
            }
            else
            {
                await _driveClient.DownloadFileAsync(node.RemoteId, cachePath, cancellationToken: CancellationToken.None);
            }

            if (File.Exists(cachePath))
            {
                var info = new FileInfo(cachePath);
                lock (node.SyncRoot)
                {
                    node.SizeBytes = (ulong)info.Length;
                }
            }

            PruneCacheIfNeeded();
            return cachePath;
        }
        finally
        {
            _activeOps.TryRemove(node.RemoteId, out _);
            _inFlightDownloads.TryRemove(cachePath, out _);
        }
    }

    private async Task EnsureHandleStagingFileAsync(
        OpenHandle handle,
        VirtualNode node,
        bool truncate,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(handle.StagingPath) && File.Exists(handle.StagingPath))
        {
            return;
        }

        lock (node.SyncRoot)
        {
            if (!string.IsNullOrWhiteSpace(node.StagingPath) && File.Exists(node.StagingPath))
            {
                handle.StagingDir = node.StagingDir;
                handle.StagingPath = node.StagingPath;
                return;
            }
        }

        var stagingDir = Path.Combine(_stagingDirectory, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stagingDir);
        var stagingPath = Path.Combine(stagingDir, GetEffectiveUploadName(node));

        if (!truncate && !string.IsNullOrEmpty(node.RemoteId) && !node.IsLocalTempOnly)
        {
            var cached = await EnsureCachedFileAsync(node, cancellationToken);
            File.Copy(cached, stagingPath, overwrite: true);
        }
        else
        {
            using (File.Create(stagingPath))
            {
            }
        }

        handle.StagingDir = stagingDir;
        handle.StagingPath = stagingPath;
        lock (node.SyncRoot)
        {
            node.StagingDir = stagingDir;
            node.StagingPath = stagingPath;
        }
    }

    private async Task<int> CommitHandleIfDirtyAsync(OpenHandle handle, VirtualNode node, CancellationToken cancellationToken)
    {
        if (!handle.IsWritable)
        {
            return 0;
        }

        await handle.IoGate.WaitAsync(cancellationToken);
        try
        {
            if (!handle.IsDirty ||
                node.IsLocalTempOnly ||
                IsAtomicTempName(node.Name) ||
                string.IsNullOrWhiteSpace(handle.StagingPath) ||
                !File.Exists(handle.StagingPath))
            {
                return 0;
            }

            if (!_nodes.TryGetValue(node.ParentIno, out var parent))
            {
                return 0;
            }

            await UploadNodeFromStagingAsync(node, parent, handle.StagingPath, cancellationToken);
            handle.IsDirty = false;
            return 0;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "FUSE flush upload failed for '{Name}'.", node.Name);
            return FuseErrno.EIo;
        }
        finally
        {
            handle.IoGate.Release();
        }
    }

    private async Task UploadNodeFromStagingAsync(
        VirtualNode node,
        VirtualNode parent,
        string stagingPath,
        CancellationToken cancellationToken)
    {
        var existingRemoteId = string.IsNullOrEmpty(node.RemoteId) ? null : node.RemoteId;
        var opKey = existingRemoteId ?? stagingPath;
        _activeOps[opKey] = 1;
        try
        {
            var uploaded = await _driveClient.UploadFileAsync(
                stagingPath,
                parent.RemoteId,
                existingRemoteFileId: existingRemoteId,
                cancellationToken: cancellationToken);

            CacheStagingFile(stagingPath, uploaded);

            lock (_treeLock)
            {
                node.RemoteId = uploaded.Id;
                node.RemoteName = uploaded.Name;
                node.MimeType = uploaded.MimeType;
                node.SizeBytes = (ulong)Math.Max(0L, uploaded.SizeBytes);
                node.ModifiedUtc = uploaded.ModifiedTimeUtc == default ? DateTimeOffset.UtcNow : uploaded.ModifiedTimeUtc;
                node.WebViewLink = uploaded.WebViewLink;
                node.IsLocalTempOnly = false;
                _remoteKeyToIno[BuildRemoteKey(isShared: false, uploaded.Id)] = node.Ino;
            }
        }
        finally
        {
            _activeOps.TryRemove(opKey, out _);
        }
    }

    private void CacheStagingFile(string stagingPath, RemoteDriveNode uploaded)
    {
        try
        {
            Directory.CreateDirectory(_cacheDirectory);
            var modified = uploaded.ModifiedTimeUtc == default ? DateTimeOffset.UtcNow : uploaded.ModifiedTimeUtc;
            var cachePath = BuildCachePath(uploaded.Id, modified);
            File.Copy(stagingPath, cachePath, overwrite: true);
            PruneCacheIfNeeded();
        }
        catch
        {
        }
    }

    private void PruneCacheIfNeeded()
    {
        try
        {
            if (!Directory.Exists(_cacheDirectory))
            {
                return;
            }

            var files = new DirectoryInfo(_cacheDirectory)
                .GetFiles()
                .OrderBy(f => f.LastAccessTimeUtc)
                .ToList();

            var totalBytes = files.Sum(f => f.Length);
            if (totalBytes <= MaxCacheBytes)
            {
                return;
            }

            foreach (var file in files)
            {
                if (totalBytes <= MaxCacheBytes)
                {
                    break;
                }

                if (_inFlightDownloads.ContainsKey(file.FullName))
                {
                    continue;
                }

                try
                {
                    var len = file.Length;
                    file.Delete();
                    totalBytes -= len;
                }
                catch
                {
                }
            }
        }
        catch
        {
        }
    }

    private bool TryResolveNodeUnsafe(string normalizedMount, string normalizedLocal, out VirtualNode? node)
    {
        node = _nodes.GetValueOrDefault(RootIno);
        if (node is null)
        {
            return false;
        }

        if (string.Equals(normalizedLocal, normalizedMount, StringComparison.Ordinal))
        {
            return true;
        }

        var prefix = normalizedMount == "/" ? "/" : normalizedMount + Path.DirectorySeparatorChar;
        var relative = normalizedLocal[prefix.Length..];
        var segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);

        foreach (var seg in segments)
        {
            if (!node.IsFolder || !node.ChildrenByName.TryGetValue(seg, out var nextIno))
            {
                node = null;
                return false;
            }

            if (!_nodes.TryGetValue(nextIno, out var nextNode))
            {
                node = null;
                return false;
            }

            node = nextNode;
        }

        return true;
    }

    private void MoveStagingEntryInTree(
        VirtualNode oldParent,
        string oldName,
        VirtualNode newParent,
        string newName,
        VirtualNode source,
        VirtualNode? existingTarget)
    {
        lock (_treeLock)
        {
            oldParent.ChildrenByName.Remove(oldName);
            if (existingTarget is not null)
            {
                newParent.ChildrenByName.Remove(newName);
                _nodes.TryRemove(existingTarget.Ino, out _);
            }

            source.ParentIno = newParent.Ino;
            source.Name = newName;
            source.RemoteName = newName;
            source.IsLocalTempOnly = IsAtomicTempName(newName) || IsFuseHiddenName(newName);
            newParent.ChildrenByName[newName] = source.Ino;
        }
    }

    private void RemoveChildFromTree(VirtualNode parent, string name, VirtualNode target)
    {
        lock (_treeLock)
        {
            parent.ChildrenByName.Remove(name);
            parent.ModifiedUtc = DateTimeOffset.UtcNow;
            if (!string.IsNullOrEmpty(target.RemoteId))
            {
                _remoteKeyToIno.TryRemove(BuildRemoteKey(parent.IsReadOnly, target.RemoteId), out _);
            }
            _nodes.TryRemove(target.Ino, out _);
        }

        if (!string.IsNullOrWhiteSpace(target.StagingDir))
        {
            TryDeleteDirectory(target.StagingDir);
        }
    }

    private FuseAttr BuildAttr(VirtualNode node)
    {
        lock (node.SyncRoot)
        {
            return FuseAttr.FromDateTime(
                node.Ino,
                node.IsFolder ? 4096ul : node.SizeBytes,
                node.IsFolder,
                node.Permissions,
                _uid,
                _gid,
                node.ModifiedUtc);
        }
    }

    private string BuildCachePath(string remoteId, DateTimeOffset modifiedUtc)
    {
        var safeId = SanitizeFileName(remoteId);
        return Path.Combine(_cacheDirectory, $"{safeId}_{modifiedUtc.UtcTicks}");
    }

    private static string GetEffectiveUploadName(VirtualNode node) =>
        SanitizeFileName(!string.IsNullOrWhiteSpace(node.RemoteName) ? node.RemoteName : node.Name);

    private static string ComputeBaseDisplayName(RemoteDriveNode remote)
    {
        var clean = SanitizeFileName(remote.Name);
        if (remote.IsFolder || !remote.IsGoogleWorkspaceDoc)
        {
            return clean;
        }

        if (ExportableWorkspaceMimes.Contains(remote.MimeType))
        {
            return clean.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ? clean : $"{clean}.pdf";
        }

        return clean.EndsWith(".desktop", StringComparison.OrdinalIgnoreCase) ? clean : $"{clean}.desktop";
    }

    private static string MakeUniqueName(string baseName, HashSet<string> usedNames)
    {
        if (!usedNames.Contains(baseName))
        {
            return baseName;
        }

        var stem = Path.GetFileNameWithoutExtension(baseName);
        var ext = Path.GetExtension(baseName);
        for (var i = 2; i < 10_000; i++)
        {
            var candidate = $"{stem} ({i}){ext}";
            if (!usedNames.Contains(candidate))
            {
                return candidate;
            }
        }

        return $"{stem}_{Guid.NewGuid():N}{ext}";
    }

    private static string SanitizeFileName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return "untitled";
        }

        var clean = raw.Replace('/', '_').Replace('\0', '_').Trim();
        if (clean is "." or ".." or "")
        {
            return "untitled";
        }

        return clean;
    }

    private static bool IsAtomicTempName(string name) =>
        name.StartsWith(".goutputstream-", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith(".~lock.", StringComparison.OrdinalIgnoreCase) ||
        IsFuseHiddenName(name);

    private static bool IsFuseHiddenName(string name) =>
        name.StartsWith(".fuse_hidden", StringComparison.OrdinalIgnoreCase);

    private static string BuildRemoteKey(bool isShared, string remoteId) =>
        $"{(isShared ? "S" : "M")}:{remoteId}";

    private static int ReadFromLocalFile(string path, long offset, int size, byte[] destBuffer, int destOffset)
    {
        using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        var fileLen = RandomAccess.GetLength(handle);
        if (offset >= fileLen)
        {
            return 0;
        }

        var toRead = (int)Math.Min(size, fileLen - offset);
        return RandomAccess.Read(handle, destBuffer.AsSpan(destOffset, toRead), offset);
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        foreach (var handle in _openHandles.Values)
        {
            handle.IoGate.Dispose();
        }
        _openHandles.Clear();

        foreach (var gate in _dirLoadGates.Values)
        {
            gate.Dispose();
        }
        _dirLoadGates.Clear();
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint geteuid();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint getegid();

    private sealed class VirtualNode
    {
        public object SyncRoot { get; } = new();
        public ulong Ino { get; init; }
        public ulong ParentIno { get; set; }
        public ulong Generation { get; init; }
        public string RemoteId { get; set; } = string.Empty;
        public string RemoteName { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public string MimeType { get; set; } = string.Empty;
        public bool IsFolder { get; set; }
        public bool IsGoogleWorkspaceDoc { get; set; }
        public bool IsExportableWorkspaceDoc { get; set; }
        public bool IsDesktopShortcut { get; set; }
        public bool IsReadOnly { get; set; }
        public bool IsLocalTempOnly { get; set; }
        public uint Permissions { get; set; }
        public ulong SizeBytes { get; set; }
        public DateTimeOffset ModifiedUtc { get; set; }
        public string? WebViewLink { get; set; }
        public byte[]? InlineBytes { get; set; }
        public string? StagingDir { get; set; }
        public string? StagingPath { get; set; }
        public DateTimeOffset ChildrenLoadedAtUtc { get; set; } = DateTimeOffset.MinValue;
        public Dictionary<string, ulong> ChildrenByName { get; } = new(StringComparer.Ordinal);
    }

    private sealed class OpenHandle
    {
        public OpenHandle(ulong fh, ulong nodeId, uint flags, bool isWritable)
        {
            Fh = fh;
            NodeId = nodeId;
            Flags = flags;
            IsWritable = isWritable;
        }

        public ulong Fh { get; }
        public ulong NodeId { get; }
        public uint Flags { get; }
        public bool IsWritable { get; }
        public SemaphoreSlim IoGate { get; } = new(1, 1);
        public string? StagingDir { get; set; }
        public string? StagingPath { get; set; }
        public bool IsDirty { get; set; }
    }
}
