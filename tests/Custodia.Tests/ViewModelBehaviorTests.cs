using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Media;
using Google;
using Google.Apis.Auth.OAuth2.Responses;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;
using TundraDrive.Desktop.ViewModels;
using TundraDrive.Desktop.Views;

namespace TundraDrive.Tests;

public sealed class ViewModelBehaviorTests
{
    [AvaloniaFact]
    public void TransferQueue_DistinguishesUploadDownloadAndDeleteStates()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("pt-BR");

        var syncProxy = DispatchProxy.Create<IDriveSyncService, StubDriveSyncProxy>();
        var queueVm = new TransferQueueViewModel(syncProxy, loc);

        var oldCompleted = new TransferQueueItem
        {
            Id = "old",
            FileName = "old.txt",
            RelativePath = "old.txt",
            Direction = TransferDirection.Upload,
            Status = TransferStatus.Completed,
            TotalBytes = 1024,
            TransferredBytes = 1024,
            CreatedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
            CompletedAtUtc = DateTimeOffset.UtcNow.AddMinutes(-4)
        };
        queueVm.UpsertTransfer(oldCompleted);
        Assert.False(queueVm.Items[0].IsUploadingActive);
        Assert.True(queueVm.Items[0].IsUploadingStatic);

        var upload = new TransferQueueItem
        {
            Id = "up",
            FileName = "foto.jpg",
            RelativePath = "foto.jpg",
            LocalPath = "/tmp/foto.jpg",
            RemoteFileId = "drv_123",
            Direction = TransferDirection.Upload,
            Status = TransferStatus.InProgress,
            TotalBytes = 100,
            TransferredBytes = 50
        };
        queueVm.UpsertTransfer(upload);
        Assert.Equal(TransferDirection.Upload, queueVm.ActiveDirection);
        Assert.True(queueVm.Items[0].IsUploadingActive);
        Assert.Equal("Envio", queueVm.Items[0].DirectionDisplay);
        Assert.Equal("/tmp", queueVm.Items[0].SubtitleText);

        queueVm.SelectedItem = queueVm.Items[0];
        Assert.True(queueVm.Items[0].IsSelected);
        Assert.True(queueVm.Items[0].HasLocalPath);
        Assert.True(queueVm.Items[0].HasRemoteFileId);

        var download = new TransferQueueItem
        {
            Id = "dl",
            FileName = "video.mp4",
            RelativePath = "sub/video.mp4",
            Direction = TransferDirection.Download,
            Status = TransferStatus.InProgress,
            TotalBytes = 100,
            TransferredBytes = 25
        };
        queueVm.UpsertTransfer(download);
        Assert.Equal(TransferDirection.Download, queueVm.ActiveDirection);
        Assert.True(queueVm.Items[0].IsDownloadingActive);
        Assert.Equal(Color.Parse("#6DD58C"), ((ISolidColorBrush)queueVm.Items[0].TransferProgressBrush).Color);

        var del = new TransferQueueItem
        {
            Id = "rm",
            FileName = "apagado.txt",
            RelativePath = "apagado.txt",
            Direction = TransferDirection.Delete,
            Status = TransferStatus.InProgress
        };
        queueVm.UpsertTransfer(del);
        Assert.Equal(TransferDirection.Delete, queueVm.ActiveDirection);
        Assert.True(queueVm.Items[0].IsDeletingActive);
        Assert.Equal("Exclusão", queueVm.Items[0].DirectionDisplay);
        Assert.Equal(Color.Parse("#F28B82"), ((ISolidColorBrush)queueVm.Items[0].TransferProgressBrush).Color);
        Assert.Equal(Color.Parse("#F28B82"), ((ISolidColorBrush)queueVm.Items[0].AccentBorderBrush).Color);

        loc.SetLanguage("en-US");
        Assert.Equal("Delete", queueVm.Items[0].DirectionDisplay);
    }

    [AvaloniaFact]
    public async Task MainWindow_FiltersNoOpSyncCompletedAndDispatchesMissingNotifications()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("pt-BR");
        var notifySpy = new RecordingNotificationService();

        var uninitVm = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        typeof(MainWindowViewModel).GetField("_notificationService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uninitVm, notifySpy);
        typeof(MainWindowViewModel).GetField("<Loc>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uninitVm, loc);

        // Per-item and per-folder sync events stay in Activity Logs without flooding desktop notifications.
        string[] suppressedSyncActions =
        [
            "SyncStarted", "SyncCompleted", "InitialFolderSyncCompleted",
            "Uploaded", "Downloaded", "LocalTrashed", "ConflictRenamed",
            "UploadFailed", "DownloadFailed"
        ];
        foreach (var act in suppressedSyncActions)
        {
            await uninitVm.DispatchNotificationForLogAsync(new SyncActivityLog
            {
                SyncFolderId = "f-1",
                Action = act,
                Message = $"Evento {act}",
                TargetPath = "/tmp/alvo"
            });
        }

        await uninitVm.DispatchNotificationForLogAsync(new SyncActivityLog
        {
            SyncFolderId = "f-1",
            Action = "RemoteTrashed",
            Message = "Exclusão local segura: item.txt",
            TargetPath = "item.txt"
        });
        await uninitVm.DispatchNotificationForLogAsync(new SyncActivityLog
        {
            SyncFolderId = "f-1",
            Action = "SyncError",
            Message = "Erro ao sincronizar pasta: timeout",
            TargetPath = "/tmp/alvo"
        });
        Assert.Empty(notifySpy.Calls);

        // Batch sync notifications fire once at start and once at finish.
        await uninitVm.DispatchSyncBatchNotificationAsync(new SyncBatchNotificationEventArgs(
            IsStart: true, 0, 0, 0, 0, false, "/tmp/Docs", "Docs"));
        await uninitVm.DispatchSyncBatchNotificationAsync(new SyncBatchNotificationEventArgs(
            IsStart: false, 4, 0, 1, 2, false, "/tmp/Docs", null));
        await uninitVm.DispatchSyncBatchNotificationAsync(new SyncBatchNotificationEventArgs(
            IsStart: false, 0, 2, 0, 1, false, "/tmp/Docs", null));
        await uninitVm.DispatchSyncBatchNotificationAsync(new SyncBatchNotificationEventArgs(
            IsStart: false, 0, 0, 0, 1, false, "/tmp/Docs", "Docs"));

        Assert.Equal(4, notifySpy.Calls.Count);
        Assert.Equal("Sincronização iniciada", notifySpy.Calls[0].Title);
        Assert.Equal("Sincronização concluída", notifySpy.Calls[1].Title);
        Assert.Contains("4", notifySpy.Calls[1].Body);
        Assert.Equal("Sincronização concluída com erros", notifySpy.Calls[2].Title);
        Assert.Equal(NotificationUrgency.Critical, notifySpy.Calls[2].Urgency);
        Assert.Equal("Sincronização concluída", notifySpy.Calls[3].Title);

        notifySpy.Calls.Clear();

        // Explicit user and account events still dispatch normally.
        string[] expectedActions =
        [
            "AccountConnect", "AccountSwitch", "AccountDisconnect", "CredentialsRevoked", "CredentialsJsonRevoked",
            "FolderMapped", "FolderUnmapped", "ModeChanged", "ApiUpload",
            "FolderPaused", "FolderResumed", "RemoteTrashed",
            "RemoteRestored", "RemoteDeletedPermanent", "TrashEmptied",
            "ManualDownload", "ManualDownloadFailed", "SyncError", "ApiUploadFailed"
        ];

        foreach (var act in expectedActions)
        {
            await uninitVm.DispatchNotificationForLogAsync(new SyncActivityLog { Action = act, Message = $"Evento {act}", TargetPath = "alvo" });
        }

        Assert.Equal(expectedActions.Length, notifySpy.Calls.Count);

        uninitVm.IsSyncActive = true;
        uninitVm.ActiveSidebarDirection = TransferDirection.Delete;
        Assert.True(uninitVm.IsSidebarDeleting);
        Assert.False(uninitVm.IsSidebarGenericSyncing);

        // Notifications from inactive accounts are ignored, and current-account notifications work cleanly
        var syncProxy = DispatchProxy.Create<IDriveSyncService, StubDriveSyncProxy>();
        typeof(MainWindowViewModel).GetField("_syncService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(uninitVm, syncProxy);
        notifySpy.Calls.Clear();
        await uninitVm.DispatchSyncBatchNotificationAsync(new SyncBatchNotificationEventArgs(
            IsStart: false, 2, 0, 0, 1, false, "/tmp/Docs", "Docs", AccountId: "other-account", AccountEmail: "other@example.com"));
        await uninitVm.DispatchSyncBatchNotificationAsync(new SyncBatchNotificationEventArgs(
            IsStart: false, 2, 0, 0, 1, false, "/tmp/Docs", "Docs", AccountId: syncProxy.CurrentAccount.Id, AccountEmail: syncProxy.CurrentAccount.EmailAddress));
        Assert.Single(notifySpy.Calls);
        Assert.Equal(Color.Parse("#F28B82"), ((ISolidColorBrush)uninitVm.SidebarSyncAccentBrush).Color);
    }

    [Fact]
    public void MainWindow_RefreshSidebarSyncState_ClearsStaleDeletingHoldWhenIdle()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("pt-BR");

        var syncProxy = DispatchProxy.Create<IDriveSyncService, StubDriveSyncProxy>();
        var queueVm = new TransferQueueViewModel(syncProxy, loc);

        var vm = (MainWindowViewModel)RuntimeHelpers.GetUninitializedObject(typeof(MainWindowViewModel));
        typeof(MainWindowViewModel).GetField("_syncService", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, syncProxy);
        typeof(MainWindowViewModel).GetField("<Loc>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, loc);
        typeof(MainWindowViewModel).GetField("<TransferQueueVm>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, queueVm);
        typeof(MainWindowViewModel).GetField("_heldSidebarDirection", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, TransferDirection.Delete);
        typeof(MainWindowViewModel).GetField("_sidebarHoldUntilMs", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(vm, Environment.TickCount64 + 10_000);

        var refreshMethod = typeof(MainWindowViewModel).GetMethod("RefreshSidebarSyncState", BindingFlags.Instance | BindingFlags.NonPublic)!;
        refreshMethod.Invoke(vm, ["SidebarMonitoring"]);

        Assert.False(vm.IsSyncActive);
        Assert.Null(vm.ActiveSidebarDirection);
        Assert.Equal(TrayVisualState.Idle, vm.GetTrayVisualState());
        Assert.DoesNotContain("Excluindo", vm.GetTrayStatusLine());
        Assert.Contains("✓", vm.GetTrayStatusLine());
    }

    [Fact]
    public async Task FileHubViewModel_SupportsMultiSelectAndBatchDownload()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("pt-BR");

        var syncProxy = DispatchProxy.Create<IDriveSyncService, StubDriveSyncProxy>();
        var stubSync = (StubDriveSyncProxy)(object)syncProxy;
        var driveProxy = DispatchProxy.Create<IGoogleDriveClient, StubDriveClientProxy>();
        var repoProxy = DispatchProxy.Create<ISyncStateRepository, StubStateRepoProxy>();
        var fileHubVm = new FileHubViewModel(repoProxy, driveProxy, syncProxy, new FilePreviewService(driveProxy), loc);

        var f1 = new FileHubItemViewModel { Name = "a.jpg", RemoteFileId = "r1", SizeBytes = 100 };
        var f2 = new FileHubItemViewModel { Name = "b.jpg", RemoteFileId = "r2", SizeBytes = 200 };
        var folder = new FileHubItemViewModel { Name = "Fotos", RemoteFileId = "r3", IsFolder = true };
        fileHubVm.Files.Add(f1);
        fileHubVm.Files.Add(f2);
        fileHubVm.Files.Add(folder);

        fileHubVm.UpdateSelectedItems([f1, f2]);
        Assert.Equal(2, fileHubVm.SelectedCount);
        Assert.True(fileHubVm.HasMultipleSelected);
        Assert.False(fileHubVm.CanPreviewSelected);
        Assert.True(fileHubVm.CanDownloadSelected);
        Assert.True(fileHubVm.CanTrashSelected);
        Assert.True(f1.IsSelected && f2.IsSelected && !folder.IsSelected);
        Assert.Equal("2 selecionado(s)", fileHubVm.SelectionCountDisplay);

        await fileHubVm.DownloadSelectedCommand.ExecuteAsync(null);
        Assert.Equal(["r1", "r2"], stubSync.DownloadedIds);
        Assert.Equal("2 arquivo(s) baixado(s).", fileHubVm.StatusSummary);

        fileHubVm.NewFolderName = "antigo";
        fileHubVm.OpenCreateFolderCommand.Execute(null);
        Assert.True(fileHubVm.IsCreateFolderOpen);
        Assert.Equal(string.Empty, fileHubVm.NewFolderName);

        // Executing again keeps the inline bar open cleanly for context-menu invocations
        fileHubVm.OpenCreateFolderCommand.Execute(null);
        Assert.True(fileHubVm.IsCreateFolderOpen);

        fileHubVm.SelectedSourceFilterIndex = 2; // Lixeira
        fileHubVm.OpenCreateFolderCommand.Execute(null);
        Assert.False(fileHubVm.IsCreateFolderOpen);
    }

    [AvaloniaFact]
    public async Task AccountsViewModel_AddAccountUsesCurrentJsonDirectlyAndImportJsonPassesCustomJson()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("pt-BR");

        var syncProxy = DispatchProxy.Create<IDriveSyncService, StubDriveSyncProxy>();
        var stubSync = (StubDriveSyncProxy)(object)syncProxy;
        var authProxy = DispatchProxy.Create<IAuthCredentialManager, StubAuthProxy>();
        var stubAuth = (StubAuthProxy)(object)authProxy;
        stubAuth.Exists = true;

        var accountsVm = new AccountsViewModel(syncProxy, authProxy, loc)
        {
            PickCredentialsFileCallback = () => Task.FromResult<string?>("/tmp/second-account.json")
        };

        await accountsVm.AddAccountCommand.ExecuteAsync(null);
        Assert.False(accountsVm.IsAddAccountPromptVisible);
        Assert.Single(stubSync.ConnectCalls);
        Assert.True(stubSync.ConnectCalls[0].AddNew);
        Assert.Null(stubSync.ConnectCalls[0].CustomJson);

        await accountsVm.ImportJsonAndAddAccountCommand.ExecuteAsync(null);
        Assert.False(accountsVm.IsAddAccountPromptVisible);
        Assert.Equal(2, stubSync.ConnectCalls.Count);
        Assert.True(stubSync.ConnectCalls[1].AddNew);
        Assert.Equal("/tmp/second-account.json", stubSync.ConnectCalls[1].CustomJson);
    }

    [Fact]
    public async Task FileHub_MediaFilesOpenLocallyWithoutRedirectingToDrive()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("pt-BR");

        var photoId = $"media-photo-{Guid.NewGuid():N}";
        var videoId = $"media-video-{Guid.NewGuid():N}";
        var docId = $"gdoc-{Guid.NewGuid():N}";

        var driveClient = new MediaTestDriveClient(
        [
            new RemoteDriveNode
            {
                Id = photoId,
                Name = "photo.jpg",
                MimeType = "image/jpeg",
                SizeBytes = 16,
                ParentIds = ["root"],
                ModifiedTimeUtc = DateTimeOffset.UtcNow
            },
            new RemoteDriveNode
            {
                Id = videoId,
                Name = "movie.mp4",
                MimeType = "video/mp4",
                SizeBytes = 200L * 1024 * 1024,
                ParentIds = ["root"],
                ModifiedTimeUtc = DateTimeOffset.UtcNow
            },
            new RemoteDriveNode
            {
                Id = docId,
                Name = "Notes",
                MimeType = "application/vnd.google-apps.document",
                IsGoogleWorkspaceDoc = true,
                SizeBytes = 0,
                ParentIds = ["root"],
                ModifiedTimeUtc = DateTimeOffset.UtcNow
            }
        ]);

        var syncProxy = DispatchProxy.Create<IDriveSyncService, StubDriveSyncProxy>();
        var repoProxy = new EmptyMediaStateRepo();
        using var previewService = new FilePreviewService(driveClient);
        using var hub = new FileHubViewModel(repoProxy, driveClient, syncProxy, previewService, loc);

        var openedLocalPaths = new List<string>();
        var openedUris = new List<Uri>();
        hub.OpenLocalFileCallback = path =>
        {
            openedLocalPaths.Add(path);
            return Task.CompletedTask;
        };
        hub.OpenExternalUriCallback = uri =>
        {
            openedUris.Add(uri);
            return Task.CompletedTask;
        };

        try
        {
            hub.SelectedSourceFilterIndex = 0;
            await hub.RefreshAsync();

            var photoItem = hub.Files.Single(f => f.RemoteFileId == photoId);
            var videoItem = hub.Files.Single(f => f.RemoteFileId == videoId);
            var docItem = hub.Files.Single(f => f.RemoteFileId == docId);

            Assert.Equal(loc.Text("FileHubOpenLocal"), photoItem.ActionLabel);
            Assert.Equal(loc.Text("FileHubOpenLocal"), videoItem.ActionLabel);
            Assert.Equal(loc.Text("FileHubOpenDrive"), docItem.ActionLabel);

            await hub.ActivateItemAsync(photoItem);
            Assert.Single(openedLocalPaths);
            Assert.True(File.Exists(openedLocalPaths[0]));
            Assert.EndsWith(".jpg", openedLocalPaths[0], StringComparison.OrdinalIgnoreCase);
            Assert.Empty(openedUris);

            await hub.ActivateItemAsync(videoItem);
            Assert.Equal(2, openedLocalPaths.Count);
            Assert.True(File.Exists(openedLocalPaths[1]));
            Assert.EndsWith(".mp4", openedLocalPaths[1], StringComparison.OrdinalIgnoreCase);
            Assert.Empty(openedUris);

            // Opening from preview pane when only thumbnail/metadata was loaded also opens locally.
            typeof(FileHubViewModel).GetField("_previewedItem", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hub, videoItem);
            typeof(FileHubViewModel).GetField("_previewLocalFilePath", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(hub, string.Empty);
            await hub.OpenPreviewedItemCommand.ExecuteAsync(null);
            Assert.Equal(3, openedLocalPaths.Count);
            Assert.Empty(openedUris);

            // Non-media Google Workspace doc opens in Drive only as fallback, and explicit OpenInDrive works for media.
            await docItem.OpenActionCommand!.ExecuteAsync(null);
            Assert.Single(openedUris);
            Assert.Contains(docId, openedUris[0].AbsoluteUri);

            await videoItem.OpenInDriveCommand!.ExecuteAsync(null);
            Assert.Equal(2, openedUris.Count);
            Assert.Contains(videoId, openedUris[1].AbsoluteUri);
        }
        finally
        {
            foreach (var p in openedLocalPaths.Distinct(StringComparer.Ordinal))
            {
                try
                {
                    if (File.Exists(p))
                    {
                        File.Delete(p);
                    }
                }
                catch
                {
                }
            }
        }
    }

    [AvaloniaFact]
    public async Task FileHubView_ShareHandles403ViewOnlyExpiredSessionAndUriDropExtraction()
    {
        var loc = new LocalizationService();
        loc.SetLanguage("pt-BR");

        var shareSync = new ShareErrorSyncStub();
        var driveProxy = new MediaTestDriveClient([]);
        var repo = new EmptyMediaStateRepo();
        using var preview = new FilePreviewService(driveProxy);
        using var hub = new FileHubViewModel(repo, driveProxy, shareSync, preview, loc);

        var item = new FileHubItemViewModel { Name = "Projeto.pdf", RemoteFileId = "rem-share-1", IsFolder = false };
        hub.Files.Add(item);
        hub.UpdateSelectedItems([item]);

        shareSync.PermissionsException = new GoogleApiException("drive", "Forbidden") { HttpStatusCode = HttpStatusCode.Forbidden };
        await hub.OpenShareCommand.ExecuteAsync(null);
        Assert.False(hub.CanManageSharePermissions);
        Assert.Equal("https://drive.google.com/file/d/rem-share-1/view", hub.ShareLinkUrl);
        Assert.Equal(loc.Text("ShareInsufficientPermissionsHint"), hub.ShareFeedbackMessage);

        shareSync.PermissionsException = null;
        shareSync.InviteException = new TokenResponseException(new TokenErrorResponse { Error = "invalid_grant" });
        hub.ShareInviteEmail = "colega@example.com";
        await hub.InviteShareEmailCommand.ExecuteAsync(null);
        Assert.Equal(loc.Text("ShareSessionExpiredError"), hub.ShareFeedbackMessage);

        var tempDir = Path.Combine(Path.GetTempPath(), $"custodia-drop-uri-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempFile = Path.Combine(tempDir, "anexo com espaco.txt");
        try
        {
            await File.WriteAllTextAsync(tempFile, "drop");
            var rawText = $"#comment\n{new Uri(tempFile).AbsoluteUri}\n{tempDir}\n";

            var extracted = FileHubView.ExtractDroppedLocalPathsFromText(rawText);
            Assert.Equal([tempFile, tempDir], extracted);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class ShareErrorSyncStub : IDriveSyncService
    {
        public Exception? PermissionsException { get; set; }
        public Exception? InviteException { get; set; }
        public DriveAccount CurrentAccount { get; } = new() { IsConnected = true, EmailAddress = "me@example.com" };
        public IReadOnlyList<DriveAccount> SavedAccounts => [CurrentAccount];
        public bool IsSyncRunning => false;
        public bool IsOnline => true;
        public event EventHandler<DriveAccount>? AccountChanged { add { } remove { } }
        public event EventHandler? AccountsListChanged { add { } remove { } }
        public event EventHandler? SyncFoldersChanged { add { } remove { } }
        public event EventHandler<TransferQueueItem>? TransferUpdated { add { } remove { } }
        public event EventHandler<SyncActivityLog>? ActivityLogged { add { } remove { } }
        public event EventHandler<bool>? ConnectivityChanged { add { } remove { } }
        public Task<bool> ProbeConnectivityAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void ReportNetworkFailure() { }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount> ConnectAccountAsync(bool addNewAccount = false, string? customCredentialsJsonPath = null, CancellationToken cancellationToken = default) => Task.FromResult(CurrentAccount);
        public Task<DriveAccount> ReconnectAccountAsync(string accountId, string? customCredentialsJsonPath = null, CancellationToken cancellationToken = default) => Task.FromResult(CurrentAccount);
        public Task<DriveAccount?> SwitchAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(CurrentAccount);
        public Task DisconnectAccountAsync(string? accountId = null, bool deleteFolderConfiguration = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeCredentialsFileAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeAllAccountsAndCredentialsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount?> RefreshAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(CurrentAccount);
        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalSyncFolder>>([]);
        public Task<LocalSyncFolder> AddSyncFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, SyncMode mode, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateSyncModeAsync(string folderId, SyncMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateFolderCustomizationAsync(string folderId, string? customAlias, string? customColorHex, string? customIconKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetFolderPausedAsync(string folderId, bool isPaused, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RemoveSyncFolderAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TriggerSyncAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TriggerFolderSyncAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<RemoteDriveNode> UploadSingleFileAsync(string localFilePath, string remoteFolderId = "root", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<string> DownloadRemoteFileAsync(string remoteFileId, string fileName, long sizeBytes = 0, bool isGoogleWorkspaceDoc = false, string? mimeType = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task TrashRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteRemoteItemPermanentlyAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyRemoteTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public IReadOnlyList<TransferQueueItem> GetTransferQueueSnapshot() => [];
        public TransferQueueStats GetTransferQueueStats() => new(0, 0, 0, 0, 0);
        public void CancelTransfer(string transferId) { }
        public void ClearCompletedTransfers() { }

        public Task<IReadOnlyList<DrivePermissionEntry>> GetRemotePermissionsAsync(string remoteFileId, CancellationToken cancellationToken = default) =>
            PermissionsException is not null ? Task.FromException<IReadOnlyList<DrivePermissionEntry>>(PermissionsException) : Task.FromResult<IReadOnlyList<DrivePermissionEntry>>([]);

        public Task<DrivePermissionEntry> ShareWithEmailAsync(string remoteFileId, string itemName, string emailAddress, bool canEdit, CancellationToken cancellationToken = default) =>
            InviteException is not null ? Task.FromException<DrivePermissionEntry>(InviteException) : Task.FromResult(new DrivePermissionEntry());
    }

    private sealed class EmptyMediaStateRepo : ISyncStateRepository
    {
        public Task<DriveAccount?> GetAccountAsync(string accountId = "default", CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task<IReadOnlyList<DriveAccount>> GetAllAccountsAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<DriveAccount>>([]);
        public Task UpsertAccountAsync(DriveAccount account, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalSyncFolder>>([]);
        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersByAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<LocalSyncFolder>>([]);
        public Task<LocalSyncFolder?> GetSyncFolderByIdAsync(string folderId, CancellationToken cancellationToken = default) => Task.FromResult<LocalSyncFolder?>(null);
        public Task UpsertSyncFolderAsync(LocalSyncFolder folder, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<int> ReattachSyncFoldersByEmailAsync(string accountId, string accountEmail, CancellationToken cancellationToken = default) => Task.FromResult(0);
        public Task DeleteSyncFolderAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteSyncFoldersByAccountAsync(string accountId, string? accountEmail = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrackedFileEntry>> GetTrackedFilesByFolderAsync(string syncFolderId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TrackedFileEntry>>([]);
        public Task<TrackedFileEntry?> GetTrackedFileAsync(string syncFolderId, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<TrackedFileEntry?>(null);
        public Task<TrackedFileEntry?> GetTrackedFileByRemoteIdAsync(string syncFolderId, string remoteFileId, CancellationToken cancellationToken = default) => Task.FromResult<TrackedFileEntry?>(null);
        public Task UpsertTrackedFileAsync(TrackedFileEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTrackedFileAsync(string entryId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrackedFileEntry>> SearchTrackedFilesAsync(string query, string? syncFolderId = null, int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TrackedFileEntry>>([]);
        public Task<long> AddActivityLogAsync(SyncActivityLog log, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<IReadOnlyList<SyncActivityLog>> GetActivityLogsAsync(ActivitySeverity? minSeverity = null, string? searchText = null, int limit = 250, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SyncActivityLog>>([]);
        public Task ClearActivityLogsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class MediaTestDriveClient : IGoogleDriveClient
    {
        private readonly IReadOnlyList<RemoteDriveNode> _nodes;

        public MediaTestDriveClient(IReadOnlyList<RemoteDriveNode> nodes)
        {
            _nodes = nodes;
        }

        public bool IsConnected => true;
        public string ActiveAccountKey => "default";
        public Task<DriveAccount> ConnectInteractiveAsync(string userKey = "default", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DriveAccount?> TryRestoreSessionAsync(string userKey = "default", CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task<DriveAccount?> SwitchSessionAsync(string userKey, CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task DisconnectAsync(string? userKey = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount> GetAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DriveAccount { IsConnected = true });

        public Task<IReadOnlyList<RemoteDriveNode>> ListChildrenAsync(string parentFolderId = "root", bool foldersOnly = false, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<RemoteDriveNode>>(_nodes.Where(n => !foldersOnly || n.IsFolder).ToList());

        public Task<IReadOnlyList<RemoteDriveNode>> ListAllRemoteFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult(_nodes);
        public Task<IReadOnlyList<RemoteDriveNode>> ListStarredFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListTrashedFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> SearchRemoteFilesAsync(string query, int maxResults = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<RemoteDriveNode?> GetFileMetadataAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.FromResult(_nodes.FirstOrDefault(n => n.Id == remoteFileId));
        public Task<RemoteDriveNode> CreateFolderAsync(string folderName, string parentFolderId, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RemoteDriveNode> FindOrCreateFolderAsync(string folderName, string parentFolderId = "root", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RemoteDriveNode> UploadFileAsync(string localFilePath, string parentFolderId, string? existingRemoteFileId = null, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RemoteDriveNode> MoveFileAsync(string remoteFileId, string? destinationParentFolderId = null, string? newName = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();

        public async Task DownloadFileAsync(string remoteFileId, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(destinationLocalPath)!);
            await File.WriteAllBytesAsync(destinationLocalPath, [0x01, 0x02, 0x03, 0x04], cancellationToken);
        }

        public Task ExportFileAsync(string remoteFileId, string exportMimeType, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task SetStarredAsync(string remoteFileId, bool starred, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TrashFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
}

internal class StubAuthProxy : DispatchProxy
{
    public bool Exists { get; set; }
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod?.Name == nameof(IAuthCredentialManager.CredentialsFileExists))
            return Exists;
        if (targetMethod?.Name == $"get_{nameof(IAuthCredentialManager.CredentialsFilePath)}")
            return "/tmp/credentials.json";
        if (targetMethod?.Name == $"get_{nameof(IAuthCredentialManager.AccountsDirectoryPath)}")
            return "/tmp/contas";
        if (targetMethod?.Name == $"get_{nameof(IAuthCredentialManager.TokensDirectoryPath)}")
            return "/tmp/tokens";
        if (targetMethod?.Name == nameof(IAuthCredentialManager.GetAccountFolderPath))
            return "/tmp/contas/test";
        if (targetMethod?.Name == nameof(IAuthCredentialManager.FindDownloadsCredentialsCandidates))
            return Array.Empty<DetectedCredentialsCandidate>();
        if (targetMethod?.Name == nameof(IAuthCredentialManager.LoadAccountSyncFoldersProfileAsync))
            return Task.FromResult<IReadOnlyList<LocalSyncFolder>>(Array.Empty<LocalSyncFolder>());
        if (targetMethod?.Name == nameof(IAuthCredentialManager.SaveAccountSyncFoldersProfileAsync)
            || targetMethod?.Name == nameof(IAuthCredentialManager.DeleteAccountSyncFoldersProfileAsync)
            || targetMethod?.Name == nameof(IAuthCredentialManager.OrganizeAccountDirectoryAsync))
            return Task.CompletedTask;
        return null;
    }
}
