using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using Microsoft.Extensions.Logging.Abstractions;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;

namespace TundraDrive.Tests;

public sealed class SyncAndTrashTests
{
    [Theory]
    [InlineData("../../evil.txt", ".._.._evil.txt")]
    [InlineData("..", "_")]
    [InlineData(".", "_")]
    [InlineData("a/b\\c\0d.pdf", "a_b_c_d.pdf")]
    public void SanitizeRemoteSegment_PreventsTraversalCharacters(string rawName, string expected)
    {
        Assert.Equal(expected, DriveSyncService.SanitizeRemoteSegment(rawName));
    }

    [Fact]
    public void ResolveSafeLocalPath_BlocksParentDirectoryEscape()
    {
        var root = Path.Combine(Path.GetTempPath(), "tundra_root_test");
        Assert.Throws<UnauthorizedAccessException>(() => DriveSyncService.ResolveSafeLocalPath(root, "../../etc/passwd"));

        var safe = DriveSyncService.ResolveSafeLocalPath(root, "sub/doc.pdf");
        Assert.StartsWith(Path.GetFullPath(root), safe);
    }

    [Theory]
    [InlineData("127.0.0.1:5080", null, null, null, true)]
    [InlineData("localhost:5080", "http://127.0.0.1:3000", "http://127.0.0.1:3000/page", "same-origin", true)]
    [InlineData("127.0.0.1:5080", "https://evil.example", null, null, false)]
    [InlineData("127.0.0.1:5080", null, "https://evil.example/csrf.html", null, false)]
    [InlineData("127.0.0.1:5080", null, null, "cross-site", false)]
    [InlineData("evil.example:5080", null, null, null, false)]
    public void EmbeddedApiServer_BlocksCrossOriginCsrfAndDnsRebinding(
        string? host,
        string? origin,
        string? referer,
        string? secFetchSite,
        bool expected)
    {
        Assert.Equal(expected, EmbeddedApiServer.IsAllowedLoopbackRequest(host, origin, referer, secFetchSite));
    }

    [Fact]
    public void EmbeddedApiServer_BlocksProtectedConfigAndShellStartupPaths()
    {
        Assert.False(EmbeddedApiServer.IsSafeLocalApiFilePath(TundraDrive.Core.Configuration.AppPaths.CredentialsFilePath, out _));
        Assert.False(EmbeddedApiServer.IsSafeLocalApiFilePath(TundraDrive.Core.Configuration.AppPaths.DatabaseFilePath, out _));

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        Assert.False(EmbeddedApiServer.IsSafeLocalApiFilePath(Path.Combine(home, ".ssh", "authorized_keys"), out _));
        Assert.False(EmbeddedApiServer.IsSafeLocalApiFilePath(Path.Combine(home, ".bashrc"), out _));

        var safeDoc = Path.Combine(Path.GetTempPath(), "relatorio.pdf");
        Assert.True(EmbeddedApiServer.IsSafeLocalApiFilePath(safeDoc, out _));
    }

    [Fact]
    public void AppSettings_DefaultConflictPolicy_PreservesConflictCopy()
    {
        var defaults = new TundraDrive.Core.Models.AppSettings();
        Assert.Equal(TundraDrive.Core.Models.ConflictResolutionPolicy.RenameConflictCopy, defaults.ConflictPolicy);
    }

    [Fact]
    public void EmbeddedApiServer_RequiresValidBearerOrApiKeyToken()
    {
        var tokenDir = Path.Combine(Path.GetTempPath(), $"custodia-token-test-{Guid.NewGuid():N}");
        var tokenFile = Path.Combine(tokenDir, "api-token");
        try
        {
            var token = EmbeddedApiServer.EnsureOrLoadApiToken(tokenFile);
            Assert.True(token.Length >= 32);
            Assert.Equal(token, EmbeddedApiServer.EnsureOrLoadApiToken(tokenFile));

            Assert.False(EmbeddedApiServer.IsAuthorizedApiRequest(token, null, null));
            Assert.False(EmbeddedApiServer.IsAuthorizedApiRequest(token, "Bearer wrong-token", null));
            Assert.True(EmbeddedApiServer.IsAuthorizedApiRequest(token, $"Bearer {token}", null));
            Assert.True(EmbeddedApiServer.IsAuthorizedApiRequest(token, null, token));

            var rotated = EmbeddedApiServer.GenerateAndPersistApiToken(tokenFile);
            Assert.NotEqual(token, rotated);
            Assert.False(EmbeddedApiServer.IsAuthorizedApiRequest(rotated, $"Bearer {token}", null));
            Assert.True(EmbeddedApiServer.IsAuthorizedApiRequest(rotated, $"Bearer {rotated}", null));
        }
        finally
        {
            if (Directory.Exists(tokenDir))
            {
                Directory.Delete(tokenDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task AuthCredentialManager_RejectsWebTypeOAuthCredentialsJson()
    {
        var mgr = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
        var tempJson = Path.Combine(Path.GetTempPath(), $"web-creds-{Guid.NewGuid():N}.json");
        try
        {
            await File.WriteAllTextAsync(tempJson, """
                {
                  "web": {
                    "client_id": "123.apps.googleusercontent.com",
                    "client_secret": "secret"
                  }
                }
                """);

            await Assert.ThrowsAsync<InvalidDataException>(() => mgr.ImportCredentialsFileAsync(tempJson, "acc_web_reject"));
        }
        finally
        {
            if (File.Exists(tempJson))
            {
                File.Delete(tempJson);
            }
        }
    }
    [Fact]
    public void AuthCredentialManager_ResolvesPerAccountCredentialsPathWhenPresent()
    {
        var mgr = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
        var defaultResolved = mgr.ResolveCredentialsFilePath("acc_nonexistent_999");
        Assert.Equal(mgr.CredentialsFilePath, defaultResolved);

        var perAccountPath = mgr.GetAccountCredentialsFilePath("acc_test_isolated");
        Directory.CreateDirectory(Path.GetDirectoryName(perAccountPath)!);
        try
        {
            File.WriteAllText(perAccountPath, "{}");
            Assert.Equal(perAccountPath, mgr.ResolveCredentialsFilePath("acc_test_isolated"));
            mgr.DeleteAccountCredentialsFile("acc_test_isolated");
            Assert.False(File.Exists(perAccountPath));
        }
        finally
        {
            if (File.Exists(perAccountPath))
            {
                File.Delete(perAccountPath);
            }
        }
    }
    [Theory]
    [InlineData("/home/user/Docs/arquivo com espaço.pdf", "/home/user/Docs/arquivo%20com%20espa%C3%A7o.pdf")]
    [InlineData("/home/user/file#1.txt", "/home/user/file%231.txt")]
    public void EncodeFreeDesktopTrashPath_PreservesSlashesForDolphinAndNautilus(string input, string expected)
    {
        var encoded = DriveSyncService.EncodeFreeDesktopTrashPath(input);
        Assert.Equal(expected, encoded);
        Assert.StartsWith("/", encoded);
        Assert.DoesNotContain("%2F", encoded, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("cache/.tundratmp.1234", true)]
    [InlineData("node_modules/pkg/index.js", true)]
    [InlineData("build/tmp.swp", true)]
    [InlineData("documentos/relatorio.pdf", false)]
    public void SyncIgnoreMatcher_RespectsTempAndConfiguredPatterns(string relativePath, bool expectedIgnored)
    {
        var patterns = new[] { "node_modules/*", "*.swp", ".git/*" };
        Assert.Equal(expectedIgnored, SyncIgnoreMatcher.IsIgnored(relativePath, patterns));
    }

    [Theory]
    [InlineData("foto.png", "image/png")]
    [InlineData("documento.pdf", "application/pdf")]
    [InlineData("video.mp4", "video/mp4")]
    public void MimeTypeHelper_ResolvesExpectedTypes(string fileName, string expectedMime)
    {
        Assert.Equal(expectedMime, MimeTypeHelper.GetMimeTypeFromFilePath(fileName));
    }

    [Fact]
    public async Task DriveSyncService_MultiFolderSync_EmitsOnlyBatchStartAndFinishNotifications()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-batch-sync-{Guid.NewGuid():N}");
        var dirA = Path.Combine(tempRoot, "PastaA");
        var dirB = Path.Combine(tempRoot, "PastaB");
        var dbPath = Path.Combine(tempRoot, "sync.db");
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);

        try
        {
            await File.WriteAllTextAsync(Path.Combine(dirA, "a1.txt"), "one");
            await File.WriteAllTextAsync(Path.Combine(dirA, "a2.txt"), "two");
            await File.WriteAllTextAsync(Path.Combine(dirB, "b1.txt"), "three");

            var factory = new SqliteConnectionFactory(dbPath);
            await DatabaseInitializer.InitializeAsync(factory);
            var repo = new SqliteSyncStateRepository(factory);

            var client = new BatchSyncFakeDriveClient();
            var settings = new InMemoryBatchSettingsService();
            var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
            using var watcher = new LocalFolderWatcherService(settings, NullLogger<LocalFolderWatcherService>.Instance);
            using var syncService = new DriveSyncService(
                client,
                repo,
                settings,
                auth,
                watcher,
                NullLogger<DriveSyncService>.Instance,
                connectivityProbe: _ => Task.FromResult(true));

            // Pre-insert mapped folders directly in repository so we control the exact batch run cleanly.
            var f1 = new LocalSyncFolder { Id = "bf-1", LocalPath = dirA, RemoteFolderId = "rem-a", RemoteFolderName = "PastaA", Mode = SyncMode.TwoWay };
            var f2 = new LocalSyncFolder { Id = "bf-2", LocalPath = dirB, RemoteFolderId = "rem-b", RemoteFolderName = "PastaB", Mode = SyncMode.TwoWay };
            await repo.UpsertSyncFolderAsync(f1);
            await repo.UpsertSyncFolderAsync(f2);

            var batchEvents = new List<SyncBatchNotificationEventArgs>();
            var uploadedLogs = 0;
            syncService.SyncBatchNotification += (_, e) =>
            {
                lock (batchEvents)
                {
                    batchEvents.Add(e);
                }
            };
            syncService.ActivityLogged += (_, log) =>
            {
                if (log.Action == "Uploaded")
                {
                    Interlocked.Increment(ref uploadedLogs);
                }
            };

            await syncService.TriggerSyncAllAsync();

            Assert.Equal(3, Volatile.Read(ref uploadedLogs));
            Assert.Equal(2, batchEvents.Count);
            Assert.True(batchEvents[0].IsStart);
            Assert.False(batchEvents[1].IsStart);
            Assert.Equal(3, batchEvents[1].TotalChanges);
            Assert.Equal(0, batchEvents[1].ErrorCount);

            // Background poll with no changes must emit 0 notifications.
            batchEvents.Clear();
            var bgMethod = typeof(DriveSyncService).GetMethod("TriggerSyncAllInternalAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;
            await (Task)bgMethod.Invoke(syncService, [false, CancellationToken.None])!;
            Assert.Empty(batchEvents);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ChangeSyncFolderLocation_MovesOrPreservesFilesSafely()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-relocate-{Guid.NewGuid():N}");
        var oldDir = Path.Combine(tempRoot, "Antiga");
        var movedDir = Path.Combine(tempRoot, "Movida");
        var unmovedDir = Path.Combine(tempRoot, "VaziaNova");
        var dbPath = Path.Combine(tempRoot, "sync.db");
        Directory.CreateDirectory(Path.Combine(oldDir, "Sub"));
        Directory.CreateDirectory(movedDir);
        Directory.CreateDirectory(unmovedDir);

        try
        {
            var topFile = Path.Combine(oldDir, "doc.txt");
            var subFile = Path.Combine(oldDir, "Sub", "nota.txt");
            await File.WriteAllTextAsync(topFile, "hello");
            await File.WriteAllTextAsync(subFile, "nested");

            var factory = new SqliteConnectionFactory(dbPath);
            await DatabaseInitializer.InitializeAsync(factory);
            var repo = new SqliteSyncStateRepository(factory);

            var client = new BatchSyncFakeDriveClient();
            var settings = new InMemoryBatchSettingsService();
            var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
            using var watcher = new LocalFolderWatcherService(settings, NullLogger<LocalFolderWatcherService>.Instance);
            using var syncService = new DriveSyncService(
                client,
                repo,
                settings,
                auth,
                watcher,
                NullLogger<DriveSyncService>.Instance,
                connectivityProbe: _ => Task.FromResult(true));

            var folder = new LocalSyncFolder
            {
                Id = "reloc-1",
                LocalPath = oldDir,
                RemoteFolderId = "rem-reloc",
                RemoteFolderName = "Antiga",
                Mode = SyncMode.TwoWay
            };
            await repo.UpsertSyncFolderAsync(folder);
            await repo.UpsertTrackedFileAsync(new TrackedFileEntry
            {
                Id = "trk-1",
                SyncFolderId = folder.Id,
                RelativePath = "doc.txt",
                RemoteFileId = "rem-doc",
                SizeBytes = 5,
                LocalModifiedAtUtc = DateTimeOffset.UtcNow,
                Md5Hash = "hash1"
            });

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                syncService.ChangeSyncFolderLocationAsync(folder.Id, Path.Combine(oldDir, "Sub"), moveExistingFiles: true));

            var relocated = await syncService.ChangeSyncFolderLocationAsync(folder.Id, movedDir, moveExistingFiles: true);
            Assert.Equal(movedDir, relocated.LocalPath);
            Assert.False(File.Exists(topFile));
            Assert.True(File.Exists(Path.Combine(movedDir, "doc.txt")));
            Assert.True(File.Exists(Path.Combine(movedDir, "Sub", "nota.txt")));
            Assert.Single(await repo.GetTrackedFilesByFolderAsync(folder.Id));

            var switchWithoutMove = await syncService.ChangeSyncFolderLocationAsync(folder.Id, unmovedDir, moveExistingFiles: false);
            Assert.Equal(unmovedDir, switchWithoutMove.LocalPath);
            Assert.True(File.Exists(Path.Combine(movedDir, "doc.txt")));
            Assert.Empty(await repo.GetTrackedFilesByFolderAsync(folder.Id));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public void LocalFolderWatcherService_DetectsVirtualDriveOverlap()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var mount = Path.Combine(home, "Custódia");

        Assert.True(LocalFolderWatcherService.IsOverlappingVirtualDrive(mount, mount));
        Assert.True(LocalFolderWatcherService.IsOverlappingVirtualDrive(mount + Path.DirectorySeparatorChar, mount));
        Assert.True(LocalFolderWatcherService.IsOverlappingVirtualDrive(Path.Combine(mount, "Meu Drive"), mount));
        Assert.True(LocalFolderWatcherService.IsOverlappingVirtualDrive(home, mount));

        Assert.False(LocalFolderWatcherService.IsOverlappingVirtualDrive(Path.Combine(home, "Documentos"), mount));
        Assert.False(LocalFolderWatcherService.IsOverlappingVirtualDrive(Path.Combine(home, "TundraLab"), mount));
    }

    [Fact]
    public async Task EmbeddedApiServer_StartsWithoutWatchingCurrentWorkingDirectory()
    {
        var originalCwd = Directory.GetCurrentDirectory();
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-api-cwd-{Guid.NewGuid():N}");
        var subDir = Path.Combine(tempRoot, "nested");
        Directory.CreateDirectory(subDir);

        int port;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        var settings = new InMemoryBatchSettingsService();
        settings.Current.EmbeddedApiEnabled = true;
        settings.Current.EmbeddedApiPort = port;

        var client = new BatchSyncFakeDriveClient();
        var dbPath = Path.Combine(tempRoot, "state.db");
        var factory = new SqliteConnectionFactory(dbPath);
        await DatabaseInitializer.InitializeAsync(factory);
        var repo = new SqliteSyncStateRepository(factory);
        var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
        using var watcher = new LocalFolderWatcherService(settings, NullLogger<LocalFolderWatcherService>.Instance);
        using var syncService = new DriveSyncService(
            client,
            repo,
            settings,
            auth,
            watcher,
            NullLogger<DriveSyncService>.Instance,
            connectivityProbe: _ => Task.FromResult(true));

        await using var apiServer = new EmbeddedApiServer(
            syncService,
            client,
            repo,
            settings,
            NullLogger<EmbeddedApiServer>.Instance);

        try
        {
            Directory.SetCurrentDirectory(subDir);
            await apiServer.StartAsync();

            Assert.True(apiServer.IsRunning, apiServer.LastError);
            using var http = new HttpClient();
            var specJson = await http.GetStringAsync($"http://127.0.0.1:{port}/api/v1/openapi.json");
            Assert.Contains("openapi", specJson, StringComparison.OrdinalIgnoreCase);

            await apiServer.StopAsync();
        }
        finally
        {
            Directory.SetCurrentDirectory(originalCwd);
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class InMemoryBatchSettingsService : IAppSettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged { add { } remove { } }
        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);
        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default) { Current = settings; return Task.CompletedTask; }
        public Task SaveSilentlyAsync(AppSettings settings, CancellationToken cancellationToken = default) { Current = settings; return Task.CompletedTask; }
    }

    private sealed class BatchSyncFakeDriveClient : IGoogleDriveClient
    {
        private readonly object _lock = new();
        private readonly Dictionary<string, RemoteDriveNode> _nodes = new(StringComparer.Ordinal);
        private int _nextId = 1;

        public bool IsConnected => true;
        public string ActiveAccountKey => "default";
        public Task<DriveAccount> ConnectInteractiveAsync(string userKey = "default", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DriveAccount?> TryRestoreSessionAsync(string userKey = "default", CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task<DriveAccount?> SwitchSessionAsync(string userKey, CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task DisconnectAsync(string? userKey = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount> GetAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DriveAccount { IsConnected = true, EmailAddress = "batch@test.com" });

        public Task<IReadOnlyList<RemoteDriveNode>> ListChildrenAsync(string parentFolderId = "root", bool foldersOnly = false, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                return Task.FromResult<IReadOnlyList<RemoteDriveNode>>(
                    _nodes.Values.Where(n => n.ParentIds.Contains(parentFolderId, StringComparer.Ordinal) && (!foldersOnly || n.IsFolder)).ToList());
            }
        }

        public Task<IReadOnlyList<RemoteDriveNode>> ListAllRemoteFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListStarredFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListTrashedFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> SearchRemoteFilesAsync(string query, int maxResults = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<RemoteDriveNode?> GetFileMetadataAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.FromResult<RemoteDriveNode?>(null);
        public Task<RemoteDriveNode> CreateFolderAsync(string folderName, string parentFolderId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RemoteDriveNode> FindOrCreateFolderAsync(string folderName, string parentFolderId = "root", CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async Task<RemoteDriveNode> UploadFileAsync(string localFilePath, string parentFolderId, string? existingRemoteFileId = null, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default)
        {
            var hashes = await FileHashUtility.ComputeHashesAsync(localFilePath, cancellationToken);
            var info = new FileInfo(localFilePath);
            lock (_lock)
            {
                var id = existingRemoteFileId ?? $"rem-{_nextId++}";
                var node = new RemoteDriveNode
                {
                    Id = id,
                    Name = info.Name,
                    MimeType = "text/plain",
                    SizeBytes = info.Length,
                    Md5Checksum = hashes.Md5Hex,
                    ModifiedTimeUtc = DateTimeOffset.UtcNow,
                    ParentIds = [parentFolderId]
                };
                _nodes[id] = node;
                return node;
            }
        }

        public Task<RemoteDriveNode> MoveFileAsync(string remoteFileId, string? destinationParentFolderId = null, string? newName = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DownloadFileAsync(string remoteFileId, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExportFileAsync(string remoteFileId, string exportMimeType, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetStarredAsync(string remoteFileId, bool starred, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TrashFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
