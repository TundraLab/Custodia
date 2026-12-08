using System.Reflection;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.Logging.Abstractions;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;
using TundraDrive.Desktop.ViewModels;

namespace TundraDrive.Tests;

public sealed class VideoPlayerTests
{
    [Fact]
    public void VideoPlayerLauncher_AutoMode_PrefersStandalonePlayersOverXdgOpenAndShowtime()
    {
        static string? AllInstalled(string bin) => bin switch
        {
            "mpv" => "/usr/bin/mpv",
            "vlc" => "/usr/bin/vlc",
            "showtime" => "/usr/bin/showtime",
            "xdg-open" => "/usr/bin/xdg-open",
            "ffplay" => "/usr/bin/ffplay",
            _ => null
        };

        var mpvSpec = VideoPlayerLauncher.BuildLaunchSpec(
            "/tmp/video.avi",
            VideoPlayerLauncher.AutoPlayerId,
            null,
            AllInstalled);
        Assert.NotNull(mpvSpec);
        Assert.Equal("/usr/bin/mpv", mpvSpec.Executable);
        Assert.Equal(["--force-window=yes", "/tmp/video.avi"], mpvSpec.Arguments);

        static string? VlcAndSystemOnly(string bin) => bin switch
        {
            "vlc" => "/usr/bin/vlc",
            "showtime" => "/usr/bin/showtime",
            "xdg-open" => "/usr/bin/xdg-open",
            _ => null
        };

        var vlcSpec = VideoPlayerLauncher.BuildLaunchSpec(
            "/tmp/video.avi",
            VideoPlayerLauncher.AutoPlayerId,
            null,
            VlcAndSystemOnly);
        Assert.NotNull(vlcSpec);
        Assert.Equal("/usr/bin/vlc", vlcSpec.Executable);
        Assert.Equal(["/tmp/video.avi"], vlcSpec.Arguments);

        static string? SystemAndFfplayOnly(string bin) => bin switch
        {
            "xdg-open" => "/usr/bin/xdg-open",
            "ffplay" => "/usr/bin/ffplay",
            _ => null
        };

        var sysFallback = VideoPlayerLauncher.BuildLaunchSpec(
            "/tmp/video.avi",
            VideoPlayerLauncher.AutoPlayerId,
            null,
            SystemAndFfplayOnly);
        Assert.NotNull(sysFallback);
        Assert.Equal("/usr/bin/xdg-open", sysFallback.Executable);
        Assert.Equal(["/tmp/video.avi"], sysFallback.Arguments);

        static string? FfplayOnly(string bin) => bin == "ffplay" ? "/usr/bin/ffplay" : null;
        var ffplaySpec = VideoPlayerLauncher.BuildLaunchSpec(
            "/tmp/video.avi",
            VideoPlayerLauncher.AutoPlayerId,
            null,
            FfplayOnly);
        Assert.NotNull(ffplaySpec);
        Assert.Equal("/usr/bin/ffplay", ffplaySpec.Executable);
        Assert.Equal(["-autoexit", "-window_title", "Custodia Player", "/tmp/video.avi"], ffplaySpec.Arguments);
    }

    [Fact]
    public void VideoPlayerLauncher_SupportsSystemExplicitAndCustomCommands()
    {
        static string? Finder(string bin) => bin switch
        {
            "xdg-open" => "/usr/bin/xdg-open",
            "showtime" => "/usr/bin/showtime",
            "flatpak" => "/usr/bin/flatpak",
            "vlc" => "/usr/bin/vlc",
            _ => null
        };

        var detected = VideoPlayerLauncher.DetectAvailablePlayers("Auto", "System", "Custom...", Finder);
        Assert.Equal(VideoPlayerLauncher.AutoPlayerId, detected[0].Id);
        Assert.Equal(VideoPlayerLauncher.SystemPlayerId, detected[1].Id);
        Assert.Contains(detected, p => p.Id == "vlc" && p.DisplayName == "VLC Media Player");
        Assert.Contains(detected, p => p.Id == "showtime" && p.DisplayName == "GNOME Showtime");
        Assert.Equal(VideoPlayerLauncher.CustomPlayerId, detected[^1].Id);

        var sysSpec = VideoPlayerLauncher.BuildLaunchSpec("/tmp/clip.avi", VideoPlayerLauncher.SystemPlayerId, null, Finder);
        Assert.NotNull(sysSpec);
        Assert.Equal("/usr/bin/xdg-open", sysSpec.Executable);
        Assert.Equal(["/tmp/clip.avi"], sysSpec.Arguments);

        var customWithPlaceholder = VideoPlayerLauncher.BuildLaunchSpec(
            "/tmp/my movie.avi",
            VideoPlayerLauncher.CustomPlayerId,
            "flatpak run io.mpv.Mpv --title=\"Family Video\" %f",
            Finder);
        Assert.NotNull(customWithPlaceholder);
        Assert.Equal("/usr/bin/flatpak", customWithPlaceholder.Executable);
        Assert.Equal(["run", "io.mpv.Mpv", "--title=Family Video", "/tmp/my movie.avi"], customWithPlaceholder.Arguments);

        var customWithoutPlaceholder = VideoPlayerLauncher.BuildLaunchSpec(
            "/tmp/clip.avi",
            VideoPlayerLauncher.CustomPlayerId,
            "vlc --fullscreen",
            Finder);
        Assert.NotNull(customWithoutPlaceholder);
        Assert.Equal("/usr/bin/vlc", customWithoutPlaceholder.Executable);
        Assert.Equal(["--fullscreen", "/tmp/clip.avi"], customWithoutPlaceholder.Arguments);
    }

    [Fact]
    public async Task FilePreviewService_SkipsVideoDownloadInPreview_AndRepairsTruncatedCacheOnPlay()
    {
        var remoteId = $"test-avi-{Guid.NewGuid():N}";
        var fullPayload = Enumerable.Range(0, 128).Select(i => (byte)(i & 0xFF)).ToArray();

        var driveProxy = DispatchProxy.Create<IGoogleDriveClient, VideoPreviewDriveProxy>();
        var driveState = (VideoPreviewDriveProxy)(object)driveProxy;
        driveState.Payload = fullPayload;

        using var previewService = new FilePreviewService(driveProxy);
        var cachePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".cache",
            "custodia",
            "preview",
            $"{remoteId}.AVI");

        try
        {
            // Previewing a remote video with a thumbnailLink must never download the full video.
            var thumbSkipped = await previewService.BuildPreviewAsync(
                "DSCF0226.AVI",
                null,
                remoteId,
                isGoogleWorkspaceDoc: false,
                mimeType: "video/x-msvideo",
                pdfPage: 1,
                CancellationToken.None,
                sizeBytes: 8_000_000,
                thumbnailLink: "https://example.invalid/thumb.jpg");
            Assert.Equal(PreviewKind.Video, thumbSkipped.Kind);
            Assert.Equal(string.Empty, thumbSkipped.LocalFilePath);
            Assert.Equal(0, driveState.DownloadCount);

            // Previewing a large remote video (> 15 MB) without thumbnailLink must also skip full download.
            var largeSkipped = await previewService.BuildPreviewAsync(
                "DSCF0999.AVI",
                null,
                remoteId,
                isGoogleWorkspaceDoc: false,
                mimeType: "video/x-msvideo",
                pdfPage: 1,
                CancellationToken.None,
                sizeBytes: 25L * 1024 * 1024,
                thumbnailLink: null);
            Assert.Equal(PreviewKind.Video, largeSkipped.Kind);
            Assert.Equal(string.Empty, largeSkipped.LocalFilePath);
            Assert.Equal(0, driveState.DownloadCount);

            // Simulate an interrupted truncated cache file (10 bytes instead of 128 bytes).
            Directory.CreateDirectory(Path.GetDirectoryName(cachePath)!);
            await File.WriteAllBytesAsync(cachePath, new byte[10]);

            var repairedPath = await previewService.EnsureLocalMediaFileAsync(
                "DSCF0226.AVI",
                null,
                remoteId,
                isGoogleWorkspaceDoc: false,
                mimeType: "video/x-msvideo",
                expectedSizeBytes: fullPayload.Length);

            Assert.Equal(cachePath, repairedPath);
            Assert.Equal(1, driveState.DownloadCount);
            Assert.Equal(fullPayload.Length, new FileInfo(cachePath).Length);

            // Subsequent playback uses the verified cached file without downloading again.
            var secondPath = await previewService.EnsureLocalMediaFileAsync(
                "DSCF0226.AVI",
                null,
                remoteId,
                isGoogleWorkspaceDoc: false,
                mimeType: "video/x-msvideo",
                expectedSizeBytes: fullPayload.Length);

            Assert.Equal(cachePath, secondPath);
            Assert.Equal(1, driveState.DownloadCount);
        }
        finally
        {
            if (File.Exists(cachePath))
            {
                File.Delete(cachePath);
            }
        }
    }

    [Fact]
    public async Task SettingsViewModel_PersistsPreferredVideoPlayerAndCustomCommand()
    {
        var settings = new InMemoryVideoSettingsService();
        var apiProxy = DispatchProxy.Create<IEmbeddedApiServer, StubInterfaceProxy>();
        var autostartProxy = DispatchProxy.Create<IAutostartManager, StubInterfaceProxy>();
        var syncProxy = DispatchProxy.Create<IDriveSyncService, StubInterfaceProxy>();
        var loc = new LocalizationService();
        var notify = new NoopNotificationService();
        var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
        using var cleaner = new MemoryCleanerService(settings, NullLogger<MemoryCleanerService>.Instance);

        var vm = new SettingsViewModel(settings, apiProxy, autostartProxy, loc, notify, auth, syncProxy, cleaner);

        var customIndex = -1;
        for (var i = 0; i < vm.VideoPlayerOptions.Count; i++)
        {
            if (string.Equals(vm.VideoPlayerOptions[i].Id, VideoPlayerLauncher.CustomPlayerId, StringComparison.Ordinal))
            {
                customIndex = i;
                break;
            }
        }

        Assert.True(customIndex >= 0);
        vm.SelectedVideoPlayerIndex = customIndex;
        Assert.True(vm.IsCustomVideoPlayerSelected);

        vm.CustomVideoPlayerCommand = "  flatpak run org.videolan.VLC %f  ";
        await vm.SaveSettingsCommand.ExecuteAsync(null);

        Assert.Equal(VideoPlayerLauncher.CustomPlayerId, settings.Current.PreferredVideoPlayer);
        Assert.Equal("flatpak run org.videolan.VLC %f", settings.Current.CustomVideoPlayerCommand);

        var reloaded = new SettingsViewModel(settings, apiProxy, autostartProxy, loc, notify, auth, syncProxy, cleaner);
        Assert.Equal(customIndex, reloaded.SelectedVideoPlayerIndex);
        Assert.True(reloaded.IsCustomVideoPlayerSelected);
        Assert.Equal("flatpak run org.videolan.VLC %f", reloaded.CustomVideoPlayerCommand);

        loc.SetLanguage("pt-BR");
        Assert.Equal("Mídia e Reprodução", loc.MediaPlaybackSectionTitle);
        loc.SetLanguage("en-US");
        Assert.Equal("Media & Playback", loc.MediaPlaybackSectionTitle);
    }

    [AvaloniaFact]
    public void FileHubViewModel_FavoriteFallbackAndVideoOptions_AreSafeWhenNothingSelected()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-hub-player-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var dbPath = Path.Combine(tempRoot, "state.db");
            var factory = new SqliteConnectionFactory(dbPath);
            DatabaseInitializer.InitializeAsync(factory).GetAwaiter().GetResult();
            var repo = new SqliteSyncStateRepository(factory);
            var settings = new InMemoryVideoSettingsService();
            var driveProxy = DispatchProxy.Create<IGoogleDriveClient, VideoPreviewDriveProxy>();
            var syncProxy = DispatchProxy.Create<IDriveSyncService, StubInterfaceProxy>();
            var loc = new LocalizationService();
            using var previewService = new FilePreviewService(driveProxy);
            using var hub = new FileHubViewModel(repo, driveProxy, syncProxy, previewService, loc, settings);

            Assert.Null(hub.SelectedItem);
            Assert.NotNull(hub.SelectedItemFavoriteIconBrush);
            Assert.False(string.IsNullOrWhiteSpace(hub.SelectedItemFavoriteIconData));
            Assert.True(hub.VideoPlayerOptions.Count >= 3);
            Assert.Equal(VideoPlayerLauncher.AutoPlayerId, hub.VideoPlayerOptions[0].Id);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    private sealed class InMemoryVideoSettingsService : IAppSettingsService
    {
        public AppSettings Current { get; private set; } = new();
        public event EventHandler<AppSettings>? SettingsChanged;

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

    private sealed class NoopNotificationService : IDesktopNotificationService
    {
        public Task NotifyAsync(
            string title,
            string body,
            NotificationUrgency urgency = NotificationUrgency.Normal,
            bool bypassThrottle = false,
            string? targetPath = null) => Task.CompletedTask;
    }

    private class VideoPreviewDriveProxy : DispatchProxy
    {
        public byte[] Payload { get; set; } = [];
        public int DownloadCount { get; private set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            if (targetMethod.Name == "get_IsConnected")
            {
                return true;
            }

            if (targetMethod.Name == nameof(IGoogleDriveClient.DownloadFileAsync) && args?.Length >= 2 && args[1] is string dest)
            {
                DownloadCount++;
                Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
                File.WriteAllBytes(dest, Payload);
                return Task.CompletedTask;
            }

            var rt = targetMethod.ReturnType;
            if (rt == typeof(void))
            {
                return null;
            }

            if (rt == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = rt.GetGenericArguments()[0];
                var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
                return fromResult.Invoke(null, [value]);
            }

            return rt.IsValueType ? Activator.CreateInstance(rt) : null;
        }
    }

    private class StubInterfaceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
            {
                return null;
            }

            var rt = targetMethod.ReturnType;
            if (rt == typeof(void))
            {
                return null;
            }

            if (rt == typeof(string))
            {
                return string.Empty;
            }

            if (rt == typeof(DriveAccount))
            {
                return new DriveAccount();
            }

            if (rt == typeof(IReadOnlyList<DriveAccount>))
            {
                return Array.Empty<DriveAccount>();
            }

            if (rt == typeof(Task))
            {
                return Task.CompletedTask;
            }

            if (rt.IsGenericType && rt.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var inner = rt.GetGenericArguments()[0];
                var value = inner.IsValueType ? Activator.CreateInstance(inner) : null;
                var fromResult = typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(inner);
                return fromResult.Invoke(null, [value]);
            }

            return rt.IsValueType ? Activator.CreateInstance(rt) : null;
        }
    }
}
