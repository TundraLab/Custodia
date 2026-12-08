using System.Security.Cryptography;
using Google.Apis.Auth.OAuth2.Responses;
using Google.Apis.Util.Store;
using Microsoft.Extensions.Logging.Abstractions;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;
using TundraDrive.Core.VirtualDrive;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;
using TundraDrive.Desktop.ViewModels;

namespace TundraDrive.Tests;

public sealed class Release410ArchitectureTests
{
    [Theory]
    [InlineData("node_modules/pkg/index.js", new[] { "node_modules" }, true)]
    [InlineData("apps/web/node_modules/lodash/index.js", new[] { "node_modules" }, true)]
    [InlineData("apps/web/Rascunhos/nota.txt", new[] { "Rascunhos" }, true)]
    [InlineData("apps/web/Rascunhos/nota.txt", new[] { "Rascunhos/" }, true)]
    [InlineData("apps/web/Rascunhos/nota.txt", new[] { "Rascunhos/*" }, true)]
    [InlineData("build/output/app.dll", new[] { "build/output" }, true)]
    [InlineData("sub/build/output/app.dll", new[] { "build/output" }, true)]
    [InlineData("docs/arquivo.custodiatmp.abc123", new[] { "*.tmp" }, true)]
    [InlineData("docs/arquivo.tundratmp.abc123", new[] { "*.tmp" }, true)]
    [InlineData("docs/relatorio.pdf", new[] { "node_modules", "Rascunhos", "*.tmp" }, false)]
    public void SyncIgnoreMatcher_BlocksPlainFolderNamesSubpathsAndCustodiaTempFiles(
        string relativePath,
        string[] patterns,
        bool expectedIgnored)
    {
        Assert.Equal(expectedIgnored, SyncIgnoreMatcher.IsIgnored(relativePath, patterns));
    }

    [Fact]
    public async Task SecureFileDataStore_EncryptsTokensAtRestAndMigratesLegacyPlaintext()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"custodia-vault-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            var masterKey = RandomNumberGenerator.GetBytes(32);
            var store = new SecureFileDataStore(tempDir, () => masterKey);

            var secretToken = new TokenResponse
            {
                AccessToken = "access-secret-123",
                RefreshToken = "refresh-secret-999"
            };

            await store.StoreAsync("acct-1", secretToken);

            var storedFile = Path.Combine(tempDir, FileDataStore.GenerateStoredKey("acct-1", typeof(TokenResponse)));
            var rawOnDisk = await File.ReadAllTextAsync(storedFile);
            Assert.StartsWith("CUSTODIA_ENC_V1:", rawOnDisk, StringComparison.Ordinal);
            Assert.DoesNotContain("refresh-secret-999", rawOnDisk, StringComparison.Ordinal);
            Assert.DoesNotContain("access-secret-123", rawOnDisk, StringComparison.Ordinal);

            var loaded = await store.GetAsync<TokenResponse>("acct-1");
            Assert.NotNull(loaded);
            Assert.Equal("refresh-secret-999", loaded.RefreshToken);
            Assert.Equal("access-secret-123", loaded.AccessToken);

            // Simulate a legacy unencrypted FileDataStore token written by an older version.
            var legacyStore = new FileDataStore(tempDir, fullPath: true);
            await legacyStore.StoreAsync("legacy-acct", new TokenResponse
            {
                AccessToken = "legacy-access",
                RefreshToken = "legacy-refresh-token"
            });

            var legacyPath = Path.Combine(tempDir, FileDataStore.GenerateStoredKey("legacy-acct", typeof(TokenResponse)));
            Assert.Contains("legacy-refresh-token", await File.ReadAllTextAsync(legacyPath), StringComparison.Ordinal);

            // Reading through SecureFileDataStore succeeds and transparently encrypts on disk.
            var migrated = await store.GetAsync<TokenResponse>("legacy-acct");
            Assert.NotNull(migrated);
            Assert.Equal("legacy-refresh-token", migrated.RefreshToken);

            var afterMigrationDisk = await File.ReadAllTextAsync(legacyPath);
            Assert.StartsWith("CUSTODIA_ENC_V1:", afterMigrationDisk, StringComparison.Ordinal);
            Assert.DoesNotContain("legacy-refresh-token", afterMigrationDisk, StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public async Task DriveSyncService_DeltaSync_SkipsUnchangedFoldersAndSelectsChangedOnes()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-delta-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var dbPath = Path.Combine(tempRoot, "custodia.db");
        var folderA = Path.Combine(tempRoot, "FolderA");
        var folderB = Path.Combine(tempRoot, "FolderB");
        Directory.CreateDirectory(folderA);
        Directory.CreateDirectory(folderB);

        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            await DatabaseInitializer.InitializeAsync(factory);
            var repo = new SqliteSyncStateRepository(factory);
            var settingsService = new DeltaTestSettingsService(tempRoot);
            var client = new DeltaTestDriveClient();
            var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
            using var watcher = new LocalFolderWatcherService(settingsService, NullLogger<LocalFolderWatcherService>.Instance);

            using var sync = new DriveSyncService(
                client,
                repo,
                settingsService,
                auth,
                watcher,
                NullLogger<DriveSyncService>.Instance,
                connectivityProbe: _ => Task.FromResult(true));

            await repo.UpsertAccountAsync(new DriveAccount
            {
                Id = "acct-delta",
                DisplayName = "Delta User",
                EmailAddress = "delta@tundralab.com",
                IsConnected = true
            });
            await sync.InitializeAsync();

            var localA = new LocalSyncFolder
            {
                Id = "folder-a",
                AccountId = "acct-delta",
                LocalPath = folderA,
                RemoteFolderId = "remote-a",
                RemoteFolderName = "FolderA",
                LastSyncedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5)
            };
            var localB = new LocalSyncFolder
            {
                Id = "folder-b",
                AccountId = "acct-delta",
                LocalPath = folderB,
                RemoteFolderId = "remote-b",
                RemoteFolderName = "FolderB",
                LastSyncedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5)
            };
            await repo.UpsertSyncFolderAsync(localA);
            await repo.UpsertSyncFolderAsync(localB);
            await repo.UpsertTrackedFileAsync(new TrackedFileEntry
            {
                SyncFolderId = localB.Id,
                RelativePath = "doc.txt",
                RemoteFileId = "remote-file-b1",
                RemoteParentId = "remote-b",
                LocalModifiedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                RemoteModifiedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                LastSyncedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5)
            });

            // 1) First run initializes baseline token and returns all folders.
            var firstSelected = await sync.FilterFoldersForPeriodicSyncAsync([localA, localB], CancellationToken.None);
            Assert.Equal(2, firstSelected.Count);
            Assert.Equal("tok-1", await repo.GetSyncMetadataAsync("changes_page_token:acct-delta"));

            // 2) Zero remote changes + zero local dirty events -> skips both folders.
            client.NextChanges = new DriveChangesPage([], null, "tok-2");
            var emptySelected = await sync.FilterFoldersForPeriodicSyncAsync([localA, localB], CancellationToken.None);
            Assert.Empty(emptySelected);
            Assert.Equal("tok-2", await repo.GetSyncMetadataAsync("changes_page_token:acct-delta"));

            // 3) Remote change affecting remote-file-b1 -> selects ONLY FolderB.
            client.NextChanges = new DriveChangesPage(
                [new DriveChangeEntry("remote-file-b1", false, new RemoteDriveNode { Id = "remote-file-b1", ParentIds = ["remote-b"] })],
                null,
                "tok-3");
            var bOnly = await sync.FilterFoldersForPeriodicSyncAsync([localA, localB], CancellationToken.None);
            Assert.Single(bOnly);
            Assert.Equal("folder-b", bOnly[0].Id);

            // 4) Local dirty event on FolderA with zero remote changes -> selects ONLY FolderA.
            sync.MarkFolderDirtyLocally("folder-a");
            client.NextChanges = new DriveChangesPage([], null, "tok-4");
            var aOnly = await sync.FilterFoldersForPeriodicSyncAsync([localA, localB], CancellationToken.None);
            Assert.Single(aOnly);
            Assert.Equal("folder-a", aOnly[0].Id);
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
    public async Task VirtualFs_ExposesSharedDrivesInRootAndListsWritableTeamDrives()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-vfs-sd-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var client = new DeltaTestDriveClient
            {
                SharedDrives = [new SharedDriveInfo("sd-eng", "Engenharia TundraLab")]
            };
            var sync = System.Reflection.DispatchProxy.Create<IDriveSyncService, StubDriveSyncProxy>();
            using var vfs = new GoogleDriveVirtualFileSystem(
                client,
                sync,
                Path.Combine(tempRoot, "cache"),
                Path.Combine(tempRoot, "staging"),
                isEnglish: false,
                NullLogger.Instance);

            var (rootErr, ptEntries) = await vfs.ReadDirAsync(GoogleDriveVirtualFileSystem.RootIno, 0, CancellationToken.None);
            Assert.Equal(0, rootErr);
            Assert.Contains(ptEntries, e => e.Name == "Drives compartilhados" && e.Type == FuseConstants.DtDir);

            var (sdErr, sdEntries) = await vfs.ReadDirAsync(GoogleDriveVirtualFileSystem.SharedDrivesIno, 0, CancellationToken.None);
            Assert.Equal(0, sdErr);
            Assert.Contains(sdEntries, e => e.Name == "Engenharia TundraLab" && e.Type == FuseConstants.DtDir);

            vfs.SetLanguage(isEnglish: true);
            var (_, enEntries) = await vfs.ReadDirAsync(GoogleDriveVirtualFileSystem.RootIno, 0, CancellationToken.None);
            Assert.Contains(enEntries, e => e.Name == "Shared drives" && e.Type == FuseConstants.DtDir);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Theory]
    [InlineData("'slate'", "cyan")]
    [InlineData("'teal'", "emerald")]
    [InlineData("'green'", "emerald")]
    [InlineData("'purple'", "purple")]
    [InlineData("'yellow'", "amber")]
    [InlineData("'orange'", "amber")]
    [InlineData("'red'", "rose")]
    [InlineData("'pink'", "rose")]
    [InlineData("'blue'", "blue")]
    [InlineData(null, "blue")]
    public void ThemeAccentService_MapsGnomeSystemAccentNamesCleanly(string? gnomeValue, string expectedAccentId)
    {
        Assert.Equal(expectedAccentId, ThemeAccentService.MapGnomeAccentName(gnomeValue));
        Assert.Equal(6, ThemeAccentService.GetAccentIndex(ThemeAccentService.SystemAccentId));
        Assert.Equal(ThemeAccentService.SystemAccentId, ThemeAccentService.GetAccentIdByIndex(6));
    }

    [Fact]
    public async Task DriveSyncService_AskBeforeOverwrite_InvokesInteractiveResolverAndHonorsApplyToRemaining()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-conflict-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var dbPath = Path.Combine(tempRoot, "custodia.db");
        var syncDir = Path.Combine(tempRoot, "Sync");
        Directory.CreateDirectory(syncDir);

        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            await DatabaseInitializer.InitializeAsync(factory);
            var repo = new SqliteSyncStateRepository(factory);
            var settingsService = new DeltaTestSettingsService(tempRoot);
            settingsService.Current.ConflictPolicy = ConflictResolutionPolicy.AskBeforeOverwrite;

            var client = new ConflictTestDriveClient();
            var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
            using var watcher = new LocalFolderWatcherService(settingsService, NullLogger<LocalFolderWatcherService>.Instance);

            using var sync = new DriveSyncService(
                client,
                repo,
                settingsService,
                auth,
                watcher,
                NullLogger<DriveSyncService>.Instance,
                connectivityProbe: _ => Task.FromResult(true));

            await repo.UpsertAccountAsync(new DriveAccount
            {
                Id = "acct-delta",
                DisplayName = "Conflict User",
                EmailAddress = "conflict@tundralab.com",
                IsConnected = true
            });
            await sync.InitializeAsync();

            var localFolder = new LocalSyncFolder
            {
                Id = "folder-conflict",
                AccountId = "acct-delta",
                LocalPath = syncDir,
                RemoteFolderId = "remote-root",
                RemoteFolderName = "Sync",
                Mode = SyncMode.TwoWay
            };
            await repo.UpsertSyncFolderAsync(localFolder);

            var localA = Path.Combine(syncDir, "a.txt");
            var localB = Path.Combine(syncDir, "b.txt");
            await File.WriteAllTextAsync(localA, "local-a-updated");
            await File.WriteAllTextAsync(localB, "local-b-updated");

            client.RemoteChildren["remote-root"] =
            [
                new RemoteDriveNode
                {
                    Id = "rem-a",
                    Name = "a.txt",
                    MimeType = "text/plain",
                    SizeBytes = 14,
                    Md5Checksum = "remote-hash-a",
                    ModifiedTimeUtc = DateTimeOffset.UtcNow,
                    ParentIds = ["remote-root"]
                },
                new RemoteDriveNode
                {
                    Id = "rem-b",
                    Name = "b.txt",
                    MimeType = "text/plain",
                    SizeBytes = 14,
                    Md5Checksum = "remote-hash-b",
                    ModifiedTimeUtc = DateTimeOffset.UtcNow,
                    ParentIds = ["remote-root"]
                }
            ];

            var baseline = DateTimeOffset.UtcNow.AddHours(-1);
            await repo.UpsertTrackedFileAsync(new TrackedFileEntry
            {
                SyncFolderId = localFolder.Id,
                RelativePath = "a.txt",
                RemoteFileId = "rem-a",
                RemoteParentId = "remote-root",
                Md5Hash = "old-md5-a",
                LocalModifiedAtUtc = baseline,
                RemoteModifiedAtUtc = baseline,
                LastSyncedAtUtc = baseline
            });
            await repo.UpsertTrackedFileAsync(new TrackedFileEntry
            {
                SyncFolderId = localFolder.Id,
                RelativePath = "b.txt",
                RemoteFileId = "rem-b",
                RemoteParentId = "remote-root",
                Md5Hash = "old-md5-b",
                LocalModifiedAtUtc = baseline,
                RemoteModifiedAtUtc = baseline,
                LastSyncedAtUtc = baseline
            });

            var promptCount = 0;
            sync.ConflictResolver = (req, _) =>
            {
                promptCount++;
                return Task.FromResult(new SyncConflictDecision(
                    SyncConflictResolutionChoice.KeepLocal,
                    ApplyToRemaining: true));
            };

            await sync.TriggerSyncAllAsync();

            Assert.Equal(1, promptCount);
            Assert.Contains("rem-a", client.UploadedRemoteIds);
            Assert.Contains("rem-b", client.UploadedRemoteIds);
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
    public async Task FileHubViewModel_LoadsAndRestoresFileRevisions()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-rev-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var dbPath = Path.Combine(tempRoot, "custodia.db");
        try
        {
            var factory = new SqliteConnectionFactory(dbPath);
            await DatabaseInitializer.InitializeAsync(factory);
            var repo = new SqliteSyncStateRepository(factory);
            var settingsService = new DeltaTestSettingsService(tempRoot);
            var client = new ConflictTestDriveClient();
            var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
            using var watcher = new LocalFolderWatcherService(settingsService, NullLogger<LocalFolderWatcherService>.Instance);

            using var sync = new DriveSyncService(
                client,
                repo,
                settingsService,
                auth,
                watcher,
                NullLogger<DriveSyncService>.Instance,
                connectivityProbe: _ => Task.FromResult(true));

            var loc = new LocalizationService();
            using var preview = new FilePreviewService(client);
            using var vm = new FileHubViewModel(repo, client, sync, preview, loc, settingsService);

            var fileItem = new FileHubItemViewModel
            {
                Name = "contrato.pdf",
                RemoteFileId = "file-123",
                MimeType = "application/pdf",
                IsFolder = false,
                IsGoogleWorkspaceDoc = false
            };

            vm.SelectedItems.Add(fileItem);
            vm.SelectedItem = fileItem;
            vm.SelectedCount = 1;

            Assert.True(vm.CanViewVersionHistory);

            await vm.OpenVersionHistoryCommand.ExecuteAsync(null);
            Assert.True(vm.IsVersionHistoryOpen);
            Assert.Equal(2, vm.VersionHistoryItems.Count);
            Assert.True(vm.VersionHistoryItems[0].IsCurrent);
            Assert.False(vm.VersionHistoryItems[0].CanRestore);
            Assert.True(vm.VersionHistoryItems[1].CanRestore);

            await vm.VersionHistoryItems[1].RestoreCommand.ExecuteAsync(null);
            Assert.Equal(("file-123", "rev-1"), Assert.Single(client.RestoredRevisions));
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class DeltaTestSettingsService : IAppSettingsService
    {
        public AppSettings Current { get; private set; }
        public event EventHandler<AppSettings>? SettingsChanged;

        public DeltaTestSettingsService(string tempRoot)
        {
            Current = new AppSettings
            {
                ActiveAccountId = "acct-delta",
                DownloadDirectory = tempRoot,
                WatchLocalChanges = false
            };
        }

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Current);

        public Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            SettingsChanged?.Invoke(this, settings);
            return Task.CompletedTask;
        }

        public Task SaveSilentlyAsync(AppSettings settings, CancellationToken cancellationToken = default)
        {
            Current = settings;
            return Task.CompletedTask;
        }
    }

    private sealed class DeltaTestDriveClient : IGoogleDriveClient
    {
        public bool IsConnected => true;
        public string ActiveAccountKey => "acct-delta";
        public string StartPageToken { get; set; } = "tok-1";
        public DriveChangesPage NextChanges { get; set; } = new([], null, "tok-1");
        public IReadOnlyList<SharedDriveInfo> SharedDrives { get; set; } = [];

        public Task<string?> GetChangesStartPageTokenAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<string?>(StartPageToken);

        public Task<DriveChangesPage> ListChangesAsync(string pageToken, int pageSize = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult(NextChanges);

        public Task<IReadOnlyList<SharedDriveInfo>> ListSharedDrivesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(SharedDrives);

        public Task<DriveAccount> ConnectInteractiveAsync(string userKey = "default", CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAccount { Id = "acct-delta", EmailAddress = "delta@tundralab.com", IsConnected = true });

        public Task<DriveAccount?> TryRestoreSessionAsync(string userKey = "default", CancellationToken cancellationToken = default) =>
            Task.FromResult<DriveAccount?>(new DriveAccount { Id = "acct-delta", EmailAddress = "delta@tundralab.com", IsConnected = true });

        public Task<DriveAccount?> SwitchSessionAsync(string userKey, CancellationToken cancellationToken = default) =>
            TryRestoreSessionAsync(userKey, cancellationToken);

        public Task DisconnectAsync(string? userKey = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<DriveAccount> GetAccountInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAccount { Id = "acct-delta", EmailAddress = "delta@tundralab.com", IsConnected = true });

        public Task<IReadOnlyList<RemoteDriveNode>> ListChildrenAsync(string parentFolderId = "root", bool foldersOnly = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<IReadOnlyList<RemoteDriveNode>> ListAllRemoteFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<IReadOnlyList<RemoteDriveNode>> ListStarredFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<IReadOnlyList<RemoteDriveNode>> ListTrashedFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<IReadOnlyList<RemoteDriveNode>> SearchRemoteFilesAsync(string query, int maxResults = 50, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<RemoteDriveNode?> GetFileMetadataAsync(string remoteFileId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RemoteDriveNode?>(null);

        public Task<RemoteDriveNode> CreateFolderAsync(string folderName, string parentFolderId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteDriveNode { Id = Guid.NewGuid().ToString("N"), Name = folderName, IsFolder = true });

        public Task<RemoteDriveNode> FindOrCreateFolderAsync(string folderName, string parentFolderId = "root", CancellationToken cancellationToken = default) =>
            CreateFolderAsync(folderName, parentFolderId, cancellationToken);

        public Task<RemoteDriveNode> UploadFileAsync(string localFilePath, string parentFolderId, string? existingRemoteFileId = null, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteDriveNode { Id = Guid.NewGuid().ToString("N"), Name = Path.GetFileName(localFilePath) });

        public Task<RemoteDriveNode> MoveFileAsync(string remoteFileId, string? destinationParentFolderId = null, string? newName = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteDriveNode { Id = remoteFileId, Name = newName ?? "file" });

        public Task DownloadFileAsync(string remoteFileId, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ExportFileAsync(string remoteFileId, string exportMimeType, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetStarredAsync(string remoteFileId, bool starred, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TrashFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class ConflictTestDriveClient : IGoogleDriveClient
    {
        public bool IsConnected => true;
        public string ActiveAccountKey => "acct-delta";
        public Dictionary<string, IReadOnlyList<RemoteDriveNode>> RemoteChildren { get; } = new(StringComparer.Ordinal);
        public List<string> UploadedRemoteIds { get; } = [];
        public List<(string FileId, string RevisionId)> RestoredRevisions { get; } = [];

        public Task<IReadOnlyList<RemoteDriveNode>> ListChildrenAsync(string parentFolderId = "root", bool foldersOnly = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(RemoteChildren.TryGetValue(parentFolderId, out var list) ? list : []);

        public Task<RemoteDriveNode> UploadFileAsync(string localFilePath, string parentFolderId, string? existingRemoteFileId = null, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default)
        {
            if (!string.IsNullOrWhiteSpace(existingRemoteFileId))
            {
                UploadedRemoteIds.Add(existingRemoteFileId);
            }

            return Task.FromResult(new RemoteDriveNode
            {
                Id = existingRemoteFileId ?? Guid.NewGuid().ToString("N"),
                Name = Path.GetFileName(localFilePath),
                MimeType = "text/plain",
                SizeBytes = new FileInfo(localFilePath).Length,
                ModifiedTimeUtc = DateTimeOffset.UtcNow,
                ParentIds = [parentFolderId]
            });
        }

        public Task<IReadOnlyList<DriveRevisionInfo>> ListFileRevisionsAsync(string remoteFileId, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DriveRevisionInfo>>(
            [
                new DriveRevisionInfo("rev-2", DateTimeOffset.UtcNow, 2048, "application/pdf", "contrato.pdf", "Gustavo", "gustavo@tundralab.com", false, IsCurrent: true),
                new DriveRevisionInfo("rev-1", DateTimeOffset.UtcNow.AddDays(-1), 1024, "application/pdf", "contrato.pdf", "Gustavo", "gustavo@tundralab.com", false, IsCurrent: false)
            ]);

        public Task<RemoteDriveNode> RestoreRevisionAsync(string remoteFileId, string revisionId, string? mimeType = null, CancellationToken cancellationToken = default)
        {
            RestoredRevisions.Add((remoteFileId, revisionId));
            return Task.FromResult(new RemoteDriveNode { Id = remoteFileId, Name = "contrato.pdf" });
        }

        public Task<DriveAccount> ConnectInteractiveAsync(string userKey = "default", CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAccount { Id = "acct-delta", EmailAddress = "conflict@tundralab.com", IsConnected = true });

        public Task<DriveAccount?> TryRestoreSessionAsync(string userKey = "default", CancellationToken cancellationToken = default) =>
            Task.FromResult<DriveAccount?>(new DriveAccount { Id = "acct-delta", EmailAddress = "conflict@tundralab.com", IsConnected = true });

        public Task<DriveAccount?> SwitchSessionAsync(string userKey, CancellationToken cancellationToken = default) =>
            TryRestoreSessionAsync(userKey, cancellationToken);

        public Task DisconnectAsync(string? userKey = null, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<DriveAccount> GetAccountInfoAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new DriveAccount { Id = "acct-delta", EmailAddress = "conflict@tundralab.com", IsConnected = true });

        public Task<IReadOnlyList<RemoteDriveNode>> ListAllRemoteFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<IReadOnlyList<RemoteDriveNode>> ListStarredFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<IReadOnlyList<RemoteDriveNode>> ListTrashedFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<IReadOnlyList<RemoteDriveNode>> SearchRemoteFilesAsync(string query, int maxResults = 50, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);

        public Task<RemoteDriveNode?> GetFileMetadataAsync(string remoteFileId, CancellationToken cancellationToken = default) =>
            Task.FromResult<RemoteDriveNode?>(null);

        public Task<RemoteDriveNode> CreateFolderAsync(string folderName, string parentFolderId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteDriveNode { Id = Guid.NewGuid().ToString("N"), Name = folderName, IsFolder = true });

        public Task<RemoteDriveNode> FindOrCreateFolderAsync(string folderName, string parentFolderId = "root", CancellationToken cancellationToken = default) =>
            CreateFolderAsync(folderName, parentFolderId, cancellationToken);

        public Task<RemoteDriveNode> MoveFileAsync(string remoteFileId, string? destinationParentFolderId = null, string? newName = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(new RemoteDriveNode { Id = remoteFileId, Name = newName ?? "file" });

        public Task DownloadFileAsync(string remoteFileId, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ExportFileAsync(string remoteFileId, string exportMimeType, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetStarredAsync(string remoteFileId, bool starred, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TrashFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}
