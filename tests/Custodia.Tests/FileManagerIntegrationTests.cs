using System.Reflection;
using System.Text.Json;
using System.Xml.Linq;
using Microsoft.Extensions.Logging.Abstractions;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Integration;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;
using TundraDrive.Desktop.ViewModels;

namespace TundraDrive.Tests;

public sealed class FileManagerIntegrationTests
{
    [Fact]
    public async Task StatusResolver_ResolvesAllStatesAndUrlsCorrectly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-fm-res-{Guid.NewGuid():N}");
        var syncDir = Path.Combine(tempRoot, "SyncedDocs");
        var subDir = Path.Combine(syncDir, "Projects", "Alpha");
        var outsideDir = Path.Combine(tempRoot, "Outside");
        Directory.CreateDirectory(subDir);
        Directory.CreateDirectory(outsideDir);

        var trackedFile = Path.Combine(subDir, "spec.pdf");
        var activeFile = Path.Combine(subDir, "video.mp4");
        var failedFile = Path.Combine(syncDir, "broken.zip");
        var ignoredFile = Path.Combine(syncDir, "draft.tmp");
        var untrackedFile = Path.Combine(syncDir, "notes.txt");
        var outsideFile = Path.Combine(outsideDir, "photo.png");

        await File.WriteAllTextAsync(trackedFile, "ok");
        await File.WriteAllTextAsync(activeFile, "uploading");
        await File.WriteAllTextAsync(failedFile, "err");
        await File.WriteAllTextAsync(ignoredFile, "tmp");
        await File.WriteAllTextAsync(untrackedFile, "new");
        await File.WriteAllTextAsync(outsideFile, "out");

        try
        {
            var folder = new LocalSyncFolder
            {
                Id = "folder-1",
                LocalPath = syncDir,
                RemoteFolderId = "remote-folder-1",
                RemoteFolderName = "Docs",
                State = FolderSyncState.Idle,
                LastSyncedAtUtc = DateTimeOffset.UtcNow,
                TrackedFileCount = 3
            };

            var sync = new FakeSyncService
            {
                Folders = [folder],
                Transfers =
                [
                    new TransferQueueItem
                    {
                        SyncFolderId = folder.Id,
                        RelativePath = "Projects/Alpha/video.mp4",
                        LocalPath = activeFile,
                        Status = TransferStatus.InProgress,
                        Direction = TransferDirection.Upload
                    },
                    new TransferQueueItem
                    {
                        SyncFolderId = folder.Id,
                        RelativePath = "broken.zip",
                        LocalPath = failedFile,
                        Status = TransferStatus.Failed,
                        Direction = TransferDirection.Upload
                    }
                ]
            };

            var repo = new FakeRepository
            {
                Entries =
                {
                    [folder.Id] =
                    [
                        new TrackedFileEntry
                        {
                            SyncFolderId = folder.Id,
                            RelativePath = "Projects/Alpha/spec.pdf",
                            RemoteFileId = "remote-spec-1",
                            IsFolder = false
                        },
                        new TrackedFileEntry
                        {
                            SyncFolderId = folder.Id,
                            RelativePath = "Projects/Alpha/video.mp4",
                            RemoteFileId = "remote-vid-1",
                            IsFolder = false
                        },
                        new TrackedFileEntry
                        {
                            SyncFolderId = folder.Id,
                            RelativePath = "broken.zip",
                            RemoteFileId = "remote-zip-1",
                            IsFolder = false
                        }
                    ]
                }
            };

            var settings = new InMemorySettingsService();
            using var resolver = new FileManagerStatusResolver(sync, repo, settings);

            var outsideDirStatus = await resolver.ResolveStatusAsync(outsideDir);
            Assert.Equal("outside", outsideDirStatus.State);
            Assert.True(outsideDirStatus.IsFolder);
            Assert.True(outsideDirStatus.CanAddFolder);
            Assert.False(outsideDirStatus.CanUpload);

            var outsideFileStatus = await resolver.ResolveStatusAsync(outsideFile);
            Assert.Equal("outside", outsideFileStatus.State);
            Assert.False(outsideFileStatus.IsFolder);
            Assert.True(outsideFileStatus.CanUpload);
            Assert.False(outsideFileStatus.CanAddFolder);

            var syncedStatus = await resolver.ResolveStatusAsync(trackedFile);
            Assert.Equal("synced", syncedStatus.State);
            Assert.Equal(FileManagerEmblems.EmblemSynced, syncedStatus.Emblem);
            Assert.Equal("https://drive.google.com/file/d/remote-spec-1/view", syncedStatus.DriveUrl);
            Assert.True(syncedStatus.CanOpenDrive);
            Assert.True(syncedStatus.CanCopyLink);

            var activeStatus = await resolver.ResolveStatusAsync(activeFile);
            Assert.Equal("syncing", activeStatus.State);
            Assert.Equal(FileManagerEmblems.EmblemSyncing, activeStatus.Emblem);

            // Active transfer bubbles up to parent directory
            var alphaDirStatus = await resolver.ResolveStatusAsync(subDir);
            Assert.Equal("syncing", alphaDirStatus.State);
            Assert.Equal(FileManagerEmblems.EmblemSyncing, alphaDirStatus.Emblem);

            // Ancestor folder with only tracked files and no transfers is synced
            var projectsDirStatus = await resolver.ResolveStatusAsync(Path.Combine(syncDir, "Projects"));
            Assert.Equal("syncing", projectsDirStatus.State);

            var failedStatus = await resolver.ResolveStatusAsync(failedFile);
            Assert.Equal("error", failedStatus.State);
            Assert.Equal(FileManagerEmblems.EmblemError, failedStatus.Emblem);

            var ignoredStatus = await resolver.ResolveStatusAsync(ignoredFile);
            Assert.Equal("ignored", ignoredStatus.State);
            Assert.Equal(string.Empty, ignoredStatus.Emblem);

            var untrackedStatus = await resolver.ResolveStatusAsync(untrackedFile);
            Assert.Equal("untracked", untrackedStatus.State);
            Assert.Equal(string.Empty, untrackedStatus.Emblem);

            // Sync root when paused overrides active/error transfers
            folder.IsPaused = true;
            resolver.InvalidateCache();

            var pausedFileStatus = await resolver.ResolveStatusAsync(activeFile);
            Assert.Equal("paused", pausedFileStatus.State);
            Assert.Equal(FileManagerEmblems.EmblemPaused, pausedFileStatus.Emblem);
            Assert.True(pausedFileStatus.IsPaused);

            var rootStatus = await resolver.ResolveStatusAsync(syncDir);
            Assert.True(rootStatus.IsSyncRoot);
            Assert.Equal("https://drive.google.com/drive/folders/remote-folder-1", rootStatus.DriveUrl);

            Assert.Equal("https://drive.google.com/drive/my-drive", FileManagerStatusResolver.BuildDriveUrl("root", true));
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
    public async Task IpcServerAndClient_HandlePingStatusBatchActionAndOfflineGracefully()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-ipc-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var syncDir = Path.Combine(tempRoot, "Work");
        Directory.CreateDirectory(syncDir);
        var filePath = Path.Combine(syncDir, "doc.txt");
        await File.WriteAllTextAsync(filePath, "hello");
        var socketPath = Path.Combine(Path.GetTempPath(), $"c-fm-test-{Guid.NewGuid():N}.sock");

        try
        {
            var offline = await FileManagerIpcClient.TrySendActionAsync("sync", [filePath], socketPath);
            Assert.False(offline.Connected);
            Assert.Null(offline.Result);
            Assert.Null(await FileManagerIpcClient.TryQueryStatusAsync(filePath, socketPath));

            var folder = new LocalSyncFolder
            {
                Id = "f-ipc",
                LocalPath = syncDir,
                RemoteFolderId = "rem-dir",
                RemoteFolderName = "Work",
                LastSyncedAtUtc = DateTimeOffset.UtcNow,
                TrackedFileCount = 1
            };

            var sync = new FakeSyncService { Folders = [folder] };
            var repo = new FakeRepository
            {
                Entries =
                {
                    [folder.Id] =
                    [
                        new TrackedFileEntry
                        {
                            SyncFolderId = folder.Id,
                            RelativePath = "doc.txt",
                            RemoteFileId = "rem-doc"
                        }
                    ]
                }
            };
            var settings = new InMemorySettingsService();
            settings.Current.Language = "en-US";
            settings.Current.DolphinIntegrationEnabled = false;

            using var resolver = new FileManagerStatusResolver(sync, repo, settings);
            using var server = new FileManagerIpcServer(
                resolver,
                sync,
                settings,
                NullLogger<FileManagerIpcServer>.Instance,
                socketPath);

            FileManagerActionRequest? capturedRequest = null;
            server.Start((req, _) =>
            {
                capturedRequest = req;
                return Task.FromResult(new FileManagerActionResult(true, Message: "Action OK", Url: "https://example.test"));
            });

            var pingRaw = await FileManagerIpcClient.TrySendRawLineAsync("""{"cmd":"ping"}""", socketPath);
            Assert.NotNull(pingRaw);
            using (var pingDoc = JsonDocument.Parse(pingRaw!))
            {
                Assert.True(pingDoc.RootElement.GetProperty("ok").GetBoolean());
                Assert.True(pingDoc.RootElement.GetProperty("nautilusEnabled").GetBoolean());
                Assert.False(pingDoc.RootElement.GetProperty("dolphinEnabled").GetBoolean());
                Assert.Equal("en-US", pingDoc.RootElement.GetProperty("language").GetString());
            }

            var statusRaw = await FileManagerIpcClient.TryQueryStatusAsync(filePath, socketPath);
            Assert.NotNull(statusRaw);
            using (var statusDoc = JsonDocument.Parse(statusRaw!))
            {
                Assert.True(statusDoc.RootElement.GetProperty("ok").GetBoolean());
                var status = statusDoc.RootElement.GetProperty("status");
                Assert.Equal("synced", status.GetProperty("state").GetString());
                Assert.Equal(FileManagerEmblems.EmblemSynced, status.GetProperty("emblem").GetString());
            }

            var batchRaw = await FileManagerIpcClient.TrySendRawLineAsync(
                JsonSerializer.Serialize(new { cmd = "status_batch", paths = new[] { syncDir, filePath } }),
                socketPath);
            Assert.NotNull(batchRaw);
            using (var batchDoc = JsonDocument.Parse(batchRaw!))
            {
                var results = batchDoc.RootElement.GetProperty("results");
                Assert.True(results.TryGetProperty(syncDir, out _));
                Assert.True(results.TryGetProperty(filePath, out _));
            }

            var (connected, actionResult) = await FileManagerIpcClient.TrySendActionAsync("copy_link", [filePath], socketPath);
            Assert.True(connected);
            Assert.NotNull(actionResult);
            Assert.True(actionResult!.Ok);
            Assert.Equal("Action OK", actionResult.Message);
            Assert.Equal("copy_link", capturedRequest?.Action);
            Assert.Equal([filePath], capturedRequest?.Paths);
        }
        finally
        {
            if (File.Exists(socketPath))
            {
                File.Delete(socketPath);
            }

            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ActionHandler_ExecutesAllShellActionsSafely()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-fm-act-{Guid.NewGuid():N}");
        var syncDir = Path.Combine(tempRoot, "Synced");
        var newDir = Path.Combine(tempRoot, "NewFolder");
        Directory.CreateDirectory(syncDir);
        Directory.CreateDirectory(newDir);

        var syncedFile = Path.Combine(syncDir, "report.pdf");
        var standaloneFile = Path.Combine(tempRoot, "upload-me.txt");
        await File.WriteAllTextAsync(syncedFile, "pdf");
        await File.WriteAllTextAsync(standaloneFile, "data");

        try
        {
            var folder = new LocalSyncFolder
            {
                Id = "f-act",
                LocalPath = syncDir,
                RemoteFolderId = "rem-dir-act",
                RemoteFolderName = "Synced",
                LastSyncedAtUtc = DateTimeOffset.UtcNow,
                TrackedFileCount = 1
            };

            var sync = new FakeSyncService { Folders = [folder] };
            var drive = new FakeDriveClient();
            var repo = new FakeRepository
            {
                Entries =
                {
                    [folder.Id] =
                    [
                        new TrackedFileEntry
                        {
                            SyncFolderId = folder.Id,
                            RelativePath = "report.pdf",
                            RemoteFileId = "rem-report"
                        }
                    ]
                }
            };

            var settings = new InMemorySettingsService();
            var loc = new LocalizationService();
            var notifications = new RecordingNotificationService();
            using var resolver = new FileManagerStatusResolver(sync, repo, settings);
            var handler = new FileManagerActionHandler(
                sync,
                drive,
                resolver,
                notifications,
                loc,
                NullLogger<FileManagerActionHandler>.Instance);

            Uri? openedUri = null;
            string? copiedText = null;
            int? shownTab = null;

            handler.OpenExternalUriCallback = uri =>
            {
                openedUri = uri;
                return Task.CompletedTask;
            };
            handler.CopyTextCallback = text =>
            {
                copiedText = text;
                return Task.CompletedTask;
            };
            handler.ShowWindowCallback = tab => shownTab = tab;

            var syncResult = await handler.ExecuteAsync(new FileManagerActionRequest("sync", [syncedFile]));
            Assert.True(syncResult.Ok);
            await Task.Delay(50);
            Assert.Contains(folder.Id, sync.TriggeredFolderIds);

            var openResult = await handler.ExecuteAsync(new FileManagerActionRequest("open_drive", [syncedFile]));
            Assert.True(openResult.Ok);
            Assert.Equal("https://drive.google.com/file/d/rem-report/view", openedUri?.AbsoluteUri);

            var copyResult = await handler.ExecuteAsync(new FileManagerActionRequest("copy_link", [syncedFile]));
            Assert.True(copyResult.Ok);
            Assert.Equal("https://drive.google.com/file/d/rem-report/view?usp=sharing", copiedText);
            Assert.Contains("rem-report", sync.EnabledLinkIds);

            var pauseResult = await handler.ExecuteAsync(new FileManagerActionRequest("toggle_pause", [syncDir]));
            Assert.True(pauseResult.Ok);
            Assert.True(folder.IsPaused);

            var resumeResult = await handler.ExecuteAsync(new FileManagerActionRequest("toggle_pause", [syncDir]));
            Assert.True(resumeResult.Ok);
            Assert.False(folder.IsPaused);

            var addFolderResult = await handler.ExecuteAsync(new FileManagerActionRequest("add_folder", [newDir]));
            Assert.True(addFolderResult.Ok);
            Assert.Single(drive.FindOrCreateFolderCalls);
            Assert.Contains(sync.Folders, f => f.LocalPath == newDir && f.RemoteFolderId == "created-NewFolder" && f.RemoteFolderId != "root");

            var uploadResult = await handler.ExecuteAsync(new FileManagerActionRequest("upload", [standaloneFile]));
            Assert.True(uploadResult.Ok);
            Assert.Contains(standaloneFile, sync.UploadedFiles);

            var showResult = await handler.ExecuteAsync(new FileManagerActionRequest("show_in_app", [syncedFile]));
            Assert.True(showResult.Ok);
            Assert.Equal(0, shownTab);

            // Disconnected guard opens Settings/Accounts tab (4)
            sync.Account = new DriveAccount { IsConnected = false };
            drive.Connected = false;
            var disconnectedResult = await handler.ExecuteAsync(new FileManagerActionRequest("upload", [standaloneFile]));
            Assert.False(disconnectedResult.Ok);
            Assert.Equal("not_connected", disconnectedResult.Error);
            Assert.Equal(4, shownTab);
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
    public async Task LinuxIntegrationService_InstallsCleansAndPreservesBookmarksAndPlaces()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-fm-inst-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var syncDir1 = Path.Combine(tempRoot, "Meus Documentos");
        var syncDir2 = Path.Combine(tempRoot, "Anotações");
        var manualBookmarkDir = Path.Combine(tempRoot, "ManualUserDir");
        Directory.CreateDirectory(syncDir1);
        Directory.CreateDirectory(syncDir2);
        Directory.CreateDirectory(manualBookmarkDir);

        try
        {
            var libExtDir = Path.Combine(tempRoot, "usr-lib-nautilus");
            Directory.CreateDirectory(libExtDir);

            var sysKioDir = Path.Combine(tempRoot, "usr-share-kio");
            Directory.CreateDirectory(sysKioDir);
            await File.WriteAllTextAsync(Path.Combine(sysKioDir, "custodia.desktop"), "[Desktop Entry]\n");

            var paths = new FileManagerIntegrationPaths(
                EmblemsDirectory: Path.Combine(tempRoot, "icons", "scalable", "emblems"),
                IconThemeRootDir: Path.Combine(tempRoot, "icons"),
                NautilusUserExtensionsDir: Path.Combine(tempRoot, "nautilus-python", "extensions"),
                NautilusUserScriptsDir: Path.Combine(tempRoot, "nautilus", "scripts", "Custódia"),
                NautilusSystemExtensionPath: Path.Combine(tempRoot, "usr-share-nautilus", "custodia_nautilus.py"),
                KioUserServiceMenusDir: Path.Combine(tempRoot, "user-kio"),
                KServices5UserMenusDir: Path.Combine(tempRoot, "user-kservices5"),
                KioSystemServiceMenusDir: sysKioDir,
                KServices5SystemMenusDir: Path.Combine(tempRoot, "usr-share-k5"),
                GtkBookmarksPath: Path.Combine(tempRoot, "gtk-3.0", "bookmarks"),
                DolphinPlacesPath: Path.Combine(tempRoot, "user-places.xbel"),
                BookmarksStatePath: Path.Combine(tempRoot, "bookmarks-state.json"),
                NautilusPythonExtensionSearchDirs: [libExtDir],
                BinaryExistsCheck: bin => bin is "nautilus" or "dolphin",
                RunCacheTools: false,
                ExecCommandOverride: "\"/usr/bin/custodia\"");

            // Seed existing manual GTK bookmark and KDE Place
            Directory.CreateDirectory(Path.GetDirectoryName(paths.GtkBookmarksPath)!);
            var manualUri = new Uri(manualBookmarkDir).AbsoluteUri;
            await File.WriteAllTextAsync(paths.GtkBookmarksPath, $"{manualUri} My Manual Folder\n");

            await File.WriteAllTextAsync(paths.DolphinPlacesPath, """
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE xbel>
                <xbel xmlns:bookmark="http://www.freedesktop.org/standards/desktop-bookmarks" xmlns:kdepriv="http://www.kde.org/kdepriv" xmlns:mime="http://www.freedesktop.org/standards/shared-mime-info">
                  <bookmark href="file:///home/user/Downloads">
                    <title>Downloads</title>
                    <info>
                      <metadata owner="http://freedesktop.org">
                        <bookmark:icon name="folder-downloads" />
                      </metadata>
                      <metadata owner="http://www.kde.org">
                        <ID>1000/1</ID>
                      </metadata>
                    </info>
                  </bookmark>
                </xbel>
                """);

            var folder1 = new LocalSyncFolder
            {
                Id = "f1",
                LocalPath = syncDir1,
                CustomAlias = "Documentos Trabalho"
            };
            var folder2 = new LocalSyncFolder
            {
                Id = "f2",
                LocalPath = syncDir2
            };

            var sync = new FakeSyncService { Folders = [folder1, folder2] };
            var settings = new InMemorySettingsService();
            settings.Current.VirtualDriveEnabled = false;
            var loc = new LocalizationService();

            using var service = new LinuxFileManagerIntegrationService(
                settings,
                sync,
                loc,
                NullLogger<LinuxFileManagerIntegrationService>.Instance,
                paths);

            // 1. Without libnautilus-python.so: writes extension, fallback scripts, emblems, Dolphin menus, and bookmarks
            await service.ApplyIntegrationAsync();

            foreach (var emblem in FileManagerEmblems.AllEmblems)
            {
                var svgPath = Path.Combine(paths.EmblemsDirectory, $"{emblem}.svg");
                Assert.True(File.Exists(svgPath), $"Missing emblem {svgPath}");
            }

            var extFile = Path.Combine(paths.NautilusUserExtensionsDir, "custodia_nautilus.py");
            Assert.True(File.Exists(extFile));
            Assert.True(Directory.Exists(paths.NautilusUserScriptsDir));
            Assert.True(File.Exists(Path.Combine(paths.NautilusUserScriptsDir, "Sincronizar agora")));

            // Switch language to English and verify stale PT scripts are cleaned up
            loc.SetLanguage("en-US");
            await service.ApplyIntegrationAsync();
            Assert.False(File.Exists(Path.Combine(paths.NautilusUserScriptsDir, "Sincronizar agora")));
            Assert.True(File.Exists(Path.Combine(paths.NautilusUserScriptsDir, "Sync now")));

            // Dolphin KF6 and KF5 menus exist and KF5 includes ServiceTypes
            var kf6Main = Path.Combine(paths.KioUserServiceMenusDir, "custodia.desktop");
            var kf5Main = Path.Combine(paths.KServices5UserMenusDir, "custodia.desktop");
            Assert.True(File.Exists(kf6Main));
            Assert.True(File.Exists(kf5Main));
            var kf6Content = await File.ReadAllTextAsync(kf6Main);
            var kf5Content = await File.ReadAllTextAsync(kf5Main);
            Assert.DoesNotContain("ServiceTypes=KonqPopupMenu/Plugin", kf6Content);
            Assert.Contains("ServiceTypes=KonqPopupMenu/Plugin", kf5Content);
            Assert.Contains("\"/usr/bin/custodia\" --shell-action sync %F", kf6Content);

            // Check GTK bookmarks preserve manual entry and append Custodia entries
            var gtkLines = await File.ReadAllLinesAsync(paths.GtkBookmarksPath);
            Assert.Contains($"{manualUri} My Manual Folder", gtkLines);
            Assert.Contains($"{new Uri(syncDir1).AbsoluteUri} Custódia - Documentos Trabalho", gtkLines);
            Assert.Contains($"{new Uri(syncDir2).AbsoluteUri} Custódia - Anotações", gtkLines);

            // Check KDE Places preserve existing Downloads entry and add Custodia entries
            var xbelDoc = XDocument.Load(paths.DolphinPlacesPath);
            var bookmarks = xbelDoc.Root!.Elements("bookmark").ToList();
            Assert.Equal(3, bookmarks.Count);
            Assert.Contains(bookmarks, b => (string?)b.Attribute("href") == "file:///home/user/Downloads");
            Assert.Contains(bookmarks, b => (string?)b.Element("title") == "Custódia - Documentos Trabalho");

            // 2. Simulate libnautilus-python.so installed: fallback scripts removed to avoid duplicates
            await File.WriteAllTextAsync(Path.Combine(libExtDir, "libnautilus-python.so"), "elf");
            var envWithNautilusPython = service.DetectEnvironment();
            Assert.True(envWithNautilusPython.IsNautilusInstalled);
            Assert.True(envWithNautilusPython.IsNautilusPythonInstalled);
            Assert.True(envWithNautilusPython.IsDolphinInstalled);
            Assert.True(envWithNautilusPython.DolphinServiceMenuInstalled);

            await service.ApplyIntegrationAsync();
            Assert.False(Directory.Exists(paths.NautilusUserScriptsDir));
            Assert.True(File.Exists(extFile));

            // 3. Disable all integrations and verify clean removal + Hidden=true override for system KIO file
            settings.Current.NautilusIntegrationEnabled = false;
            settings.Current.DolphinIntegrationEnabled = false;
            settings.Current.FileManagerBookmarksEnabled = false;
            await service.ApplyIntegrationAsync();

            Assert.False(File.Exists(extFile));
            var kf6Override = await File.ReadAllTextAsync(kf6Main);
            Assert.Contains("Hidden=true", kf6Override);
            Assert.False(File.Exists(kf5Main));
            Assert.False(service.DetectEnvironment().DolphinServiceMenuInstalled);

            // Manual GTK bookmark preserved while Custodia entries are removed
            var gtkAfterDisable = await File.ReadAllLinesAsync(paths.GtkBookmarksPath);
            Assert.Single(gtkAfterDisable);
            Assert.Equal($"{manualUri} My Manual Folder", gtkAfterDisable[0]);

            // Existing KDE Downloads preserved while Custodia entries are removed
            var xbelAfterDisable = XDocument.Load(paths.DolphinPlacesPath);
            var remainingPlaces = xbelAfterDisable.Root!.Elements("bookmark").ToList();
            Assert.Single(remainingPlaces);
            Assert.Equal("file:///home/user/Downloads", (string?)remainingPlaces[0].Attribute("href"));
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
    public async Task LinuxIntegrationService_VirtualDriveMode_PinsSingleCustodiaEntryAndCleansLegacyPrefixedBookmarks()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-fm-vfs-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);

        var virtualMountDir = Path.Combine(tempRoot, "Custódia");
        var manualBookmarkDir = Path.Combine(tempRoot, "ManualUserDir");
        var syncDir1 = Path.Combine(tempRoot, "Modelos");
        var syncDir2 = Path.Combine(tempRoot, "AreaTrabalho");
        Directory.CreateDirectory(virtualMountDir);
        Directory.CreateDirectory(manualBookmarkDir);
        Directory.CreateDirectory(syncDir1);
        Directory.CreateDirectory(syncDir2);

        try
        {
            var paths = new FileManagerIntegrationPaths(
                EmblemsDirectory: Path.Combine(tempRoot, "icons", "scalable", "emblems"),
                IconThemeRootDir: Path.Combine(tempRoot, "icons"),
                NautilusUserExtensionsDir: Path.Combine(tempRoot, "nautilus-python", "extensions"),
                NautilusUserScriptsDir: Path.Combine(tempRoot, "nautilus", "scripts", "Custódia"),
                NautilusSystemExtensionPath: Path.Combine(tempRoot, "usr-share-nautilus", "custodia_nautilus.py"),
                KioUserServiceMenusDir: Path.Combine(tempRoot, "user-kio"),
                KServices5UserMenusDir: Path.Combine(tempRoot, "user-kservices5"),
                KioSystemServiceMenusDir: Path.Combine(tempRoot, "usr-share-kio"),
                KServices5SystemMenusDir: Path.Combine(tempRoot, "usr-share-k5"),
                GtkBookmarksPath: Path.Combine(tempRoot, "gtk-3.0", "bookmarks"),
                DolphinPlacesPath: Path.Combine(tempRoot, "user-places.xbel"),
                BookmarksStatePath: Path.Combine(tempRoot, "bookmarks-state.json"),
                NautilusPythonExtensionSearchDirs: [Path.Combine(tempRoot, "usr-lib-nautilus")],
                BinaryExistsCheck: bin => bin is "nautilus" or "dolphin",
                RunCacheTools: false,
                ExecCommandOverride: "\"/usr/bin/custodia\"");

            Directory.CreateDirectory(Path.GetDirectoryName(paths.GtkBookmarksPath)!);
            var manualUri = new Uri(manualBookmarkDir).AbsoluteUri;
            var legacyUri1 = new Uri(syncDir1).AbsoluteUri;
            var legacyUri2 = new Uri(syncDir2).AbsoluteUri;
            await File.WriteAllTextAsync(
                paths.GtkBookmarksPath,
                $"{manualUri} My Manual Folder\n{legacyUri1} Custódia - Modelos\n{legacyUri2} Custódia - Área de trabalho\n");

            await File.WriteAllTextAsync(paths.DolphinPlacesPath, $"""
                <?xml version="1.0" encoding="UTF-8"?>
                <!DOCTYPE xbel>
                <xbel xmlns:bookmark="http://www.freedesktop.org/standards/desktop-bookmarks" xmlns:kdepriv="http://www.kde.org/kdepriv" xmlns:mime="http://www.freedesktop.org/standards/shared-mime-info">
                  <bookmark href="file:///home/user/Downloads">
                    <title>Downloads</title>
                    <info>
                      <metadata owner="http://freedesktop.org">
                        <bookmark:icon name="folder-downloads" />
                      </metadata>
                      <metadata owner="http://www.kde.org">
                        <ID>1000/1</ID>
                      </metadata>
                    </info>
                  </bookmark>
                  <bookmark href="{legacyUri1}">
                    <title>Custódia - Modelos</title>
                    <info>
                      <metadata owner="http://freedesktop.org">
                        <bookmark:icon name="custodia" />
                      </metadata>
                      <metadata owner="http://www.kde.org">
                        <ID>custodia-sync-f1</ID>
                      </metadata>
                    </info>
                  </bookmark>
                </xbel>
                """);

            var sync = new FakeSyncService
            {
                Folders =
                [
                    new LocalSyncFolder { Id = "f1", LocalPath = syncDir1, CustomAlias = "Modelos" },
                    new LocalSyncFolder { Id = "f2", LocalPath = syncDir2, CustomAlias = "Área de trabalho" }
                ]
            };

            var settings = new InMemorySettingsService();
            settings.Current.VirtualDriveEnabled = true;
            settings.Current.FileManagerBookmarksEnabled = true;
            settings.Current.VirtualDriveMountPath = virtualMountDir;

            var loc = new LocalizationService();
            using var service = new LinuxFileManagerIntegrationService(
                settings,
                sync,
                loc,
                NullLogger<LinuxFileManagerIntegrationService>.Instance,
                paths);

            await service.ApplyIntegrationAsync();

            var virtualUri = new Uri(virtualMountDir).AbsoluteUri;
            var gtkLines = await File.ReadAllLinesAsync(paths.GtkBookmarksPath);
            Assert.Contains($"{manualUri} My Manual Folder", gtkLines);
            Assert.Contains($"{virtualUri} Custódia", gtkLines);
            Assert.DoesNotContain(gtkLines, line => line.Contains("Custódia - ", StringComparison.Ordinal));

            var xbelDoc = XDocument.Load(paths.DolphinPlacesPath);
            var places = xbelDoc.Root!.Elements("bookmark").ToList();
            Assert.Equal(2, places.Count);
            Assert.Contains(places, b => (string?)b.Attribute("href") == "file:///home/user/Downloads");

            XNamespace bookmarkNs = "http://www.freedesktop.org/standards/desktop-bookmarks";
            var custodiaPlace = places.FirstOrDefault(b => (string?)b.Attribute("href") == virtualUri);
            Assert.NotNull(custodiaPlace);
            Assert.Equal("Custódia", (string?)custodiaPlace!.Element("title"));
            Assert.Equal("custodia", (string?)custodiaPlace.Descendants(bookmarkNs + "icon").FirstOrDefault()?.Attribute("name"));
            Assert.Contains(custodiaPlace.Descendants("ID"), id => (string?)id == "custodia-sync-virtual-drive");
            Assert.DoesNotContain(places, b => b.Descendants("ID").Any(id => (string?)id == "custodia-sync-f1"));

            settings.Current.FileManagerBookmarksEnabled = false;
            await service.ApplyIntegrationAsync();

            var gtkAfterDisable = await File.ReadAllLinesAsync(paths.GtkBookmarksPath);
            Assert.Single(gtkAfterDisable);
            Assert.Equal($"{manualUri} My Manual Folder", gtkAfterDisable[0]);

            var xbelAfterDisable = XDocument.Load(paths.DolphinPlacesPath);
            var remainingPlaces = xbelAfterDisable.Root!.Elements("bookmark").ToList();
            Assert.Single(remainingPlaces);
            Assert.Equal("file:///home/user/Downloads", (string?)remainingPlaces[0].Attribute("href"));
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
    public void ShellCliArguments_ParsesActionStatusAndFileUris()
    {
        Assert.True(ShellCliArguments.TryParseShellAction(
            ["--shell-action", "sync", "file:///tmp/Minha%20Pasta", "/tmp/arquivo.pdf"],
            out var action,
            out var paths));
        Assert.Equal("sync", action);
        Assert.Equal(["/tmp/Minha Pasta", "/tmp/arquivo.pdf"], paths);

        Assert.True(ShellCliArguments.TryParseShellAction(
            ["--shell-action=COPY_LINK", "/tmp/item.txt"],
            out var eqAction,
            out var eqPaths));
        Assert.Equal("copy_link", eqAction);
        Assert.Equal(["/tmp/item.txt"], eqPaths);

        Assert.True(ShellCliArguments.TryParseShellStatus(
            ["--shell-status", "file:///tmp/Test%20Dir"],
            out var statusPath));
        Assert.Equal("/tmp/Test Dir", statusPath);

        Assert.True(ShellCliArguments.TryParseShellStatus(
            ["--shell-status=/tmp/plain"],
            out var eqStatusPath));
        Assert.Equal("/tmp/plain", eqStatusPath);

        Assert.False(ShellCliArguments.TryParseShellAction(["--shell-action"], out _, out _));
        Assert.False(ShellCliArguments.TryParseShellStatus(["--normal-start"], out _));
    }

    [Fact]
    public async Task SettingsViewModel_PersistsFileManagerIntegrationSettings()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-fm-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var settingsService = new InMemorySettingsService();
            var loc = new LocalizationService();
            var apiProxy = DispatchProxy.Create<IEmbeddedApiServer, ApiStubProxy>();
            var autostartProxy = DispatchProxy.Create<IAutostartManager, AutostartStubProxy>();
            var syncProxy = new FakeSyncService();
            var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
            var notify = new RecordingNotificationService();
            using var cleaner = new MemoryCleanerService(settingsService, NullLogger<MemoryCleanerService>.Instance);
            var integration = new FakeFileManagerIntegrationService();

            var vm = new SettingsViewModel(
                settingsService,
                apiProxy,
                autostartProxy,
                loc,
                notify,
                auth,
                syncProxy,
                cleaner,
                null,
                integration);

            Assert.True(vm.NautilusIntegrationEnabled);
            Assert.True(vm.DolphinIntegrationEnabled);
            Assert.True(vm.FileManagerBookmarksEnabled);
            Assert.True(vm.VirtualDriveEnabled);
            Assert.Contains("emblemas", vm.NautilusIntegrationStatusText, StringComparison.OrdinalIgnoreCase);

            vm.NautilusIntegrationEnabled = false;
            vm.DolphinIntegrationEnabled = true;
            vm.FileManagerBookmarksEnabled = false;
            vm.VirtualDriveEnabled = false;

            await vm.SaveSettingsCommand.ExecuteAsync(null);

            Assert.False(settingsService.Current.NautilusIntegrationEnabled);
            Assert.True(settingsService.Current.DolphinIntegrationEnabled);
            Assert.False(settingsService.Current.FileManagerBookmarksEnabled);
            Assert.False(settingsService.Current.VirtualDriveEnabled);
            Assert.True(integration.ApplyCount >= 1);

            await vm.ReapplyFileManagerIntegrationCommand.ExecuteAsync(null);
            Assert.True(vm.HasFileManagerFeedback);
            Assert.True(integration.ApplyCount >= 2);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class InMemorySettingsService : IAppSettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged;

        public Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Current);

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

    private sealed class FakeFileManagerIntegrationService : IFileManagerIntegrationService
    {
        public int ApplyCount { get; private set; }

        public FileManagerEnvironmentStatus DetectEnvironment() =>
            new(true, true, true, true, false, true);

        public Task ApplyIntegrationAsync(CancellationToken cancellationToken = default)
        {
            ApplyCount++;
            return Task.CompletedTask;
        }

        public Task UpdateBookmarksAsync(CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeSyncService : IDriveSyncService
    {
        public DriveAccount Account { get; set; } = new() { Id = "default", IsConnected = true, EmailAddress = "user@test.com" };
        public DriveAccount CurrentAccount => Account;
        public IReadOnlyList<DriveAccount> SavedAccounts => [Account];
        public bool IsSyncRunning => false;
        public bool IsOnline => true;

        public List<LocalSyncFolder> Folders { get; set; } = [];
        public List<TransferQueueItem> Transfers { get; set; } = [];
        public List<string> TriggeredFolderIds { get; } = [];
        public List<string> EnabledLinkIds { get; } = [];
        public List<string> UploadedFiles { get; } = [];

        public event EventHandler<DriveAccount>? AccountChanged { add { } remove { } }
        public event EventHandler? AccountsListChanged { add { } remove { } }
        public event EventHandler? SyncFoldersChanged;
        public event EventHandler<TransferQueueItem>? TransferUpdated { add { } remove { } }
        public event EventHandler<SyncActivityLog>? ActivityLogged { add { } remove { } }
        public event EventHandler<bool>? ConnectivityChanged { add { } remove { } }

        public Task<bool> ProbeConnectivityAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public void ReportNetworkFailure() { }
        public Task InitializeAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount> ConnectAccountAsync(bool addNewAccount = false, string? customCredentialsJsonPath = null, CancellationToken cancellationToken = default) => Task.FromResult(Account);
        public Task<DriveAccount> ReconnectAccountAsync(string accountId, string? customCredentialsJsonPath = null, CancellationToken cancellationToken = default) => Task.FromResult(Account);
        public Task<DriveAccount?> SwitchAccountAsync(string accountId, CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(Account);
        public Task DisconnectAccountAsync(string? accountId = null, bool deleteFolderConfiguration = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeCredentialsFileAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeAllAccountsAndCredentialsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount?> RefreshAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(Account);

        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LocalSyncFolder>>(Folders.ToArray());

        public Task<LocalSyncFolder> AddSyncFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, SyncMode mode, CancellationToken cancellationToken = default)
        {
            var folder = new LocalSyncFolder
            {
                Id = $"added-{Folders.Count + 1}",
                LocalPath = localPath,
                RemoteFolderId = remoteFolderId,
                RemoteFolderName = remoteFolderName,
                Mode = mode
            };
            Folders.Add(folder);
            SyncFoldersChanged?.Invoke(this, EventArgs.Empty);
            return Task.FromResult(folder);
        }

        public Task UpdateSyncModeAsync(string folderId, SyncMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateFolderCustomizationAsync(string folderId, string? customAlias, string? customColorHex, string? customIconKey, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetFolderPausedAsync(string folderId, bool isPaused, CancellationToken cancellationToken = default)
        {
            var folder = Folders.FirstOrDefault(f => f.Id == folderId);
            if (folder is not null)
            {
                folder.IsPaused = isPaused;
                folder.State = isPaused ? FolderSyncState.Paused : FolderSyncState.Idle;
                SyncFoldersChanged?.Invoke(this, EventArgs.Empty);
            }

            return Task.CompletedTask;
        }

        public Task RemoveSyncFolderAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TriggerSyncAllAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task TriggerFolderSyncAsync(string folderId, CancellationToken cancellationToken = default)
        {
            TriggeredFolderIds.Add(folderId);
            return Task.CompletedTask;
        }

        public Task<RemoteDriveNode> UploadSingleFileAsync(string localFilePath, string remoteFolderId = "root", CancellationToken cancellationToken = default)
        {
            UploadedFiles.Add(localFilePath);
            return Task.FromResult(new RemoteDriveNode { Id = "uploaded-1", Name = Path.GetFileName(localFilePath) });
        }

        public Task<string> DownloadRemoteFileAsync(string remoteFileId, string fileName, long sizeBytes = 0, bool isGoogleWorkspaceDoc = false, string? mimeType = null, CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
        public Task TrashRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreRemoteItemAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteRemoteItemPermanentlyAsync(string remoteFileId, string itemName, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyRemoteTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<string> EnableAnyoneLinkAsync(string remoteFileId, string itemName, bool canEdit, CancellationToken cancellationToken = default)
        {
            EnabledLinkIds.Add(remoteFileId);
            return Task.FromResult($"https://drive.google.com/file/d/{remoteFileId}/view?usp=sharing");
        }

        public IReadOnlyList<TransferQueueItem> GetTransferQueueSnapshot() => Transfers;
        public TransferQueueStats GetTransferQueueStats() => new(0, 0, 0, 0, Transfers.Count);
        public void CancelTransfer(string transferId) { }
        public void ClearCompletedTransfers() { }
    }

    private sealed class FakeDriveClient : IGoogleDriveClient
    {
        public bool Connected { get; set; } = true;
        public bool IsConnected => Connected;
        public string ActiveAccountKey => "default";
        public List<(string Name, string ParentId)> FindOrCreateFolderCalls { get; } = [];

        public Task<DriveAccount> ConnectInteractiveAsync(string userKey = "default", CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<DriveAccount?> TryRestoreSessionAsync(string userKey = "default", CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task<DriveAccount?> SwitchSessionAsync(string userKey, CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(null);
        public Task DisconnectAsync(string? userKey = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount> GetAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult(new DriveAccount());
        public Task<IReadOnlyList<RemoteDriveNode>> ListChildrenAsync(string parentFolderId = "root", bool foldersOnly = false, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListAllRemoteFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListStarredFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> ListTrashedFilesAsync(int maxResults = 200, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<IReadOnlyList<RemoteDriveNode>> SearchRemoteFilesAsync(string query, int maxResults = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<RemoteDriveNode>>([]);
        public Task<RemoteDriveNode?> GetFileMetadataAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.FromResult<RemoteDriveNode?>(null);
        public Task<RemoteDriveNode> CreateFolderAsync(string folderName, string parentFolderId, CancellationToken cancellationToken = default) => Task.FromResult(new RemoteDriveNode { Id = $"created-{folderName}", Name = folderName, IsFolder = true });

        public Task<RemoteDriveNode> FindOrCreateFolderAsync(string folderName, string parentFolderId = "root", CancellationToken cancellationToken = default)
        {
            FindOrCreateFolderCalls.Add((folderName, parentFolderId));
            return Task.FromResult(new RemoteDriveNode { Id = $"created-{folderName}", Name = folderName, IsFolder = true });
        }

        public Task<RemoteDriveNode> UploadFileAsync(string localFilePath, string parentFolderId, string? existingRemoteFileId = null, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<RemoteDriveNode> MoveFileAsync(string remoteFileId, string? destinationParentFolderId = null, string? newName = null, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task DownloadFileAsync(string remoteFileId, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ExportFileAsync(string remoteFileId, string exportMimeType, string destinationLocalPath, Action<long>? onBytesTransferred = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task SetStarredAsync(string remoteFileId, bool starred, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task TrashFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RestoreFileAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeletePermanentlyAsync(string remoteFileId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task EmptyTrashAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class FakeRepository : ISyncStateRepository
    {
        public Dictionary<string, IReadOnlyList<TrackedFileEntry>> Entries { get; } = new(StringComparer.Ordinal);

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

        public Task<IReadOnlyList<TrackedFileEntry>> GetTrackedFilesByFolderAsync(string syncFolderId, CancellationToken cancellationToken = default) =>
            Task.FromResult(Entries.TryGetValue(syncFolderId, out var list) ? list : []);

        public Task<TrackedFileEntry?> GetTrackedFileAsync(string syncFolderId, string relativePath, CancellationToken cancellationToken = default) => Task.FromResult<TrackedFileEntry?>(null);
        public Task<TrackedFileEntry?> GetTrackedFileByRemoteIdAsync(string syncFolderId, string remoteFileId, CancellationToken cancellationToken = default) => Task.FromResult<TrackedFileEntry?>(null);
        public Task UpsertTrackedFileAsync(TrackedFileEntry entry, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task DeleteTrackedFileAsync(string entryId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<TrackedFileEntry>> SearchTrackedFilesAsync(string query, string? syncFolderId = null, int limit = 50, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<TrackedFileEntry>>([]);
        public Task<long> AddActivityLogAsync(SyncActivityLog log, CancellationToken cancellationToken = default) => Task.FromResult(0L);
        public Task<IReadOnlyList<SyncActivityLog>> GetActivityLogsAsync(ActivitySeverity? minSeverity = null, string? searchText = null, int limit = 250, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<SyncActivityLog>>([]);
        public Task ClearActivityLogsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private class ApiStubProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_IsRunning")
                return false;
            if (targetMethod?.Name == "get_BoundAddress")
                return "http://127.0.0.1:5080";
            return null;
        }
    }

    private class AutostartStubProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_IsSupported")
                return true;
            if (targetMethod?.Name == "get_DesktopEntryPath")
                return "/tmp/custodia.desktop";
            if (targetMethod?.Name == "IsEnabled")
                return false;
            return null;
        }
    }
}
