using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using Avalonia.Headless.XUnit;
using Microsoft.Extensions.Logging.Abstractions;
using TundraDrive.Api;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Drive;
using TundraDrive.Core.Models;
using TundraDrive.Core.Persistence;
using TundraDrive.Core.Remote;
using TundraDrive.Core.Security;
using TundraDrive.Core.Sync;
using TundraDrive.Desktop.Localization;
using TundraDrive.Desktop.Services;
using TundraDrive.Desktop.ViewModels;

namespace TundraDrive.Tests;

public sealed class RemoteControlTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public void RemoteCrypto_NormalizeUrls_RequiresTlsForPublicAndAllowsPrivateOrLoopback()
    {
        Assert.True(RemoteCrypto.TryNormalizeRelayUrls("relay.tundralab.com/", out var httpPub, out var wsPub, out _));
        Assert.Equal("https://relay.tundralab.com/", httpPub!.AbsoluteUri);
        Assert.Equal("wss://relay.tundralab.com/", wsPub!.AbsoluteUri);

        Assert.False(RemoteCrypto.TryNormalizeRelayUrls("http://relay.tundralab.com", out _, out _, out var err));
        Assert.Contains("HTTPS", err!, StringComparison.OrdinalIgnoreCase);

        Assert.True(RemoteCrypto.TryNormalizeRelayUrls("http://127.0.0.1:8090", out var httpLocal, out var wsLocal, out _));
        Assert.Equal("http://127.0.0.1:8090/", httpLocal!.AbsoluteUri);
        Assert.Equal("ws://127.0.0.1:8090/", wsLocal!.AbsoluteUri);

        Assert.True(RemoteCrypto.TryNormalizeRelayUrls("http://192.168.1.40:8090", out _, out var wsLan, out _));
        Assert.Equal("ws://192.168.1.40:8090/", wsLan!.AbsoluteUri);
    }

    [Fact]
    public void RemoteCrypto_EncryptDecrypt_BlocksTamperingAndExpiredTimestamp()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var now = DateTimeOffset.UtcNow;
        var envelope = RemoteCrypto.Encrypt(key, "host-1", "dev-1", "msg-1", "{\"hello\":1}", now);

        var plaintext = RemoteCrypto.Decrypt(key, envelope, referenceUtc: now);
        Assert.Equal("{\"hello\":1}", plaintext);

        var cipherBytes = RemoteCrypto.Base64UrlDecode(envelope.CiphertextB64);
        cipherBytes[0] ^= 0xFF;
        var tampered = envelope with { CiphertextB64 = RemoteCrypto.Base64UrlEncode(cipherBytes) };
        Assert.ThrowsAny<CryptographicException>(() => RemoteCrypto.Decrypt(key, tampered, referenceUtc: now));

        var expired = envelope with { SentAtUtc = now.AddMinutes(-10) };
        Assert.Throws<CryptographicException>(() => RemoteCrypto.Decrypt(key, expired, referenceUtc: now));
    }

    [Fact]
    public async Task RemoteCommandDispatcher_FullPairingEncryptedCommandsReplayAndRevocation()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-remote-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var storePath = Path.Combine(tempRoot, "remote-devices.json");
            var store = new JsonRemoteDeviceStore(storePath);
            var fakeSync = new RemoteTestSyncService();
            var dispatcher = new RemoteCommandDispatcher(fakeSync, store, NullLogger<RemoteCommandDispatcher>.Instance);

            var session = await dispatcher.CreatePairingSessionAsync("https://relay.example.com", "Meu Fedora");
            Assert.StartsWith("custodia://pair?v=1&", session.QrUri, StringComparison.Ordinal);
            Assert.Equal(8, session.VerificationPin.Length);
            Assert.All(session.VerificationPin, ch => Assert.True(char.IsAsciiDigit(ch)));
            Assert.DoesNotContain("&pin=", session.QrUri, StringComparison.OrdinalIgnoreCase);
            Assert.False(session.HasBeenScanned);

            if (OperatingSystem.IsLinux())
            {
                Assert.Equal("0600", PosixPermissionHelper.GetOctalPermissions(storePath));
            }

            // Simulate mobile scanning QR code first -> sends encrypted pair.scan so PC reveals 8-digit PIN.
            var rootSecret = RemoteCrypto.Base64UrlDecode(session.RootSecretBase64);
            var deviceId = "phone-pixel-8";
            var scanKey = RemoteCrypto.DerivePairingScanKey(rootSecret, session.PairCode);
            var scanEnvelope = RemoteCrypto.Encrypt(
                scanKey,
                session.HostId,
                deviceId,
                "scan-msg-1",
                JsonSerializer.Serialize(new RemotePairScanInnerPayload(session.PairCode, "Pixel 8 Pro", DateTimeOffset.UtcNow), JsonOptions));
            var scanRes = dispatcher.HandlePairScan(scanEnvelope);
            Assert.True(scanRes.Ok);
            Assert.True(dispatcher.ActivePairingSession!.HasBeenScanned);
            Assert.Equal("Pixel 8 Pro", dispatcher.ActivePairingSession.ScannedByDeviceName);

            // Typing a WRONG 8-digit 2FA code -> must fail.
            var wrongPin = session.VerificationPin == "00000000" ? "99999999" : "00000000";
            var wrongKey = RemoteCrypto.DerivePairingEnvelopeKey(rootSecret, session.PairCode, wrongPin);
            var wrongInnerJson = JsonSerializer.Serialize(
                new RemotePairCompleteInnerPayload(session.PairCode, deviceId, "Pixel 8 Pro", wrongPin),
                JsonOptions);
            var wrongEnvelope = RemoteCrypto.Encrypt(
                wrongKey,
                session.HostId,
                deviceId,
                "pair-msg-bad",
                wrongInnerJson);
            var wrongResult = await dispatcher.CompletePairingAsync(wrongEnvelope, "Meu Fedora");
            Assert.False(wrongResult.Ok);
            Assert.NotNull(dispatcher.ActivePairingSession);

            // Now send with the matching 8-digit 2FA PIN displayed on PC.
            var pairingKey = RemoteCrypto.DerivePairingEnvelopeKey(rootSecret, session.PairCode, session.VerificationPin);
            var pairInnerJson = JsonSerializer.Serialize(
                new RemotePairCompleteInnerPayload(session.PairCode, deviceId, "Pixel 8 Pro", session.VerificationPin),
                JsonOptions);
            var pairEnvelope = RemoteCrypto.Encrypt(
                pairingKey,
                session.HostId,
                deviceId,
                "pair-msg-1",
                pairInnerJson);

            var pairResult = await dispatcher.CompletePairingAsync(pairEnvelope, "Meu Fedora");
            Assert.True(pairResult.Ok);
            Assert.True(pairResult.PairedNewDevice);
            Assert.NotNull(pairResult.ResponseEnvelope);
            Assert.Null(dispatcher.ActivePairingSession);

            // Replay of the same pairing packet must fail.
            var replayPair = await dispatcher.CompletePairingAsync(pairEnvelope, "Meu Fedora");
            Assert.False(replayPair.Ok);

            // Mobile derives the exact same per-device AES-256-GCM key and decrypts ACK.
            var deviceKey = RemoteCrypto.DeriveDeviceKey(rootSecret, deviceId, session.VerificationPin);
            var ackJson = RemoteCrypto.Decrypt(deviceKey, pairResult.ResponseEnvelope);
            var ack = JsonSerializer.Deserialize<RemotePairCompletedAck>(ackJson, JsonOptions);
            Assert.NotNull(ack);
            Assert.True(ack.Paired);
            Assert.Equal("Meu Fedora", ack.HostName);

            async Task<RemoteCommandResponse> SendCommandAsync(string msgId, RemoteCommandRequest req)
            {
                var reqJson = JsonSerializer.Serialize(req, JsonOptions);
                var env = RemoteCrypto.Encrypt(deviceKey, session.HostId, deviceId, msgId, reqJson);
                var res = await dispatcher.HandleCommandAsync(env, "Meu Fedora");
                Assert.True(res.Ok, res.Error);
                Assert.NotNull(res.ResponseEnvelope);
                var respJson = RemoteCrypto.Decrypt(deviceKey, res.ResponseEnvelope);
                return JsonSerializer.Deserialize<RemoteCommandResponse>(respJson, JsonOptions)!;
            }

            var statusResp = await SendCommandAsync("cmd-1", new RemoteCommandRequest("r1", "status.get"));
            Assert.True(statusResp.Ok);

            var foldersResp = await SendCommandAsync("cmd-2", new RemoteCommandRequest("r2", "folders.list"));
            Assert.True(foldersResp.Ok);

            var folderPayload = JsonSerializer.SerializeToElement(new { folderId = "f-docs" }, JsonOptions);
            var triggerFolderResp = await SendCommandAsync("cmd-3", new RemoteCommandRequest("r3", "sync.trigger_folder", folderPayload));
            Assert.True(triggerFolderResp.Ok);
            await Task.Delay(50);
            Assert.Contains("f-docs", fakeSync.TriggeredFolders);

            var triggerAllResp = await SendCommandAsync("cmd-4", new RemoteCommandRequest("r4", "sync.trigger_all"));
            Assert.True(triggerAllResp.Ok);
            await Task.Delay(50);
            Assert.True(fakeSync.TriggerAllCount >= 1);

            var pauseResp = await SendCommandAsync("cmd-5", new RemoteCommandRequest("r5", "folders.pause", folderPayload));
            Assert.True(pauseResp.Ok);
            Assert.True(fakeSync.PausedStates["f-docs"]);

            var resumeResp = await SendCommandAsync("cmd-6", new RemoteCommandRequest("r6", "folders.resume", folderPayload));
            Assert.True(resumeResp.Ok);
            Assert.False(fakeSync.PausedStates["f-docs"]);

            var unknownResp = await SendCommandAsync("cmd-7", new RemoteCommandRequest("r7", "shell.exec"));
            Assert.False(unknownResp.Ok);

            // Replay same MessageId must fail.
            var dupEnv = RemoteCrypto.Encrypt(deviceKey, session.HostId, deviceId, "cmd-1", "{\"requestId\":\"r1\",\"command\":\"ping\"}");
            var dupRes = await dispatcher.HandleCommandAsync(dupEnv, "Meu Fedora");
            Assert.False(dupRes.Ok);

            // Revoke device -> further commands rejected.
            Assert.True(await store.RemoveDeviceAsync(deviceId));
            var afterRevokeEnv = RemoteCrypto.Encrypt(deviceKey, session.HostId, deviceId, "cmd-8", "{\"requestId\":\"r8\",\"command\":\"ping\"}");
            var afterRevokeRes = await dispatcher.HandleCommandAsync(afterRevokeEnv, "Meu Fedora");
            Assert.False(afterRevokeRes.Ok);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public void QrCodeGenerator_BuildsSpecPatternsAndBitmap()
    {
        var uri = "custodia://pair?v=1&h=0123456789abcdef0123456789abcdef&n=Fedora&r=https%3A%2F%2Frelay.tundralab.com&c=abcdef123456&k=xyz_secret_1234567890abcdef";
        var matrix = QrCodeGenerator.EncodeText(uri);
        var size = matrix.GetLength(0);
        Assert.Equal(size, matrix.GetLength(1));
        Assert.InRange(size, 45, 97);

        // Verify 3 Finder center squares (3x3 black cores).
        Assert.True(matrix[3, 3]);
        Assert.True(matrix[3, size - 4]);
        Assert.True(matrix[size - 4, 3]);
        Assert.False(matrix[1, 1]);
        Assert.False(matrix[1, size - 2]);
        Assert.False(matrix[size - 2, 1]);

        // Verify dark module at (size - 8, 8) and alternating timing pattern at row 6.
        Assert.True(matrix[size - 8, 8]);
        Assert.True(matrix[6, 8]);
        Assert.False(matrix[6, 9]);

        // Verify Format Info copies match bit-for-bit around finders.
        for (var i = 0; i <= 5; i++)
        {
            Assert.Equal(matrix[8, i], matrix[size - 1 - i, 8]);
        }

        var (pixelSize, bgraPixels) = QrCodeGenerator.RenderCircularBgraPixels(matrix, 240);
        Assert.True(pixelSize >= 240);
        // Outside the circular QR badge (top-left corner) must be transparent (alpha == 0).
        Assert.Equal(0, bgraPixels[3]);
        // Exact center of circular QR disc must be opaque (alpha == 255).
        var centerOffset = ((pixelSize / 2) * pixelSize + (pixelSize / 2)) * 4;
        Assert.Equal(255, bgraPixels[centerOffset + 3]);

        using var bitmap = QrCodeGenerator.RenderBitmap(uri, 240);
        Assert.Equal(pixelSize, bitmap.PixelSize.Width);
        Assert.Equal(bitmap.PixelSize.Width, bitmap.PixelSize.Height);
    }

    [AvaloniaFact]
    public async Task SettingsViewModel_PersistsRemoteControlSettingsAndGeneratesQr()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-remote-vm-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var settings = new InMemoryRemoteSettingsService();
            var store = new JsonRemoteDeviceStore(Path.Combine(tempRoot, "remote-devices.json"));
            var sync = new RemoteTestSyncService();
            var dispatcher = new RemoteCommandDispatcher(sync, store, NullLogger<RemoteCommandDispatcher>.Instance);
            using var remoteControl = new RemoteControlClientService(
                settings,
                store,
                dispatcher,
                NullLogger<RemoteControlClientService>.Instance);

            var apiProxy = DispatchProxy.Create<IEmbeddedApiServer, StubProxy>();
            var autostartProxy = DispatchProxy.Create<IAutostartManager, StubProxy>();
            var loc = new LocalizationService();
            var notify = new NoopNotify();
            var auth = new AuthCredentialManager(NullLogger<AuthCredentialManager>.Instance);
            using var cleaner = new MemoryCleanerService(settings, NullLogger<MemoryCleanerService>.Instance);

            var vm = new SettingsViewModel(
                settings,
                apiProxy,
                autostartProxy,
                loc,
                notify,
                auth,
                sync,
                cleaner,
                remoteControl: remoteControl);

            Assert.False(vm.RemoteControlEnabled);
            Assert.False(vm.RemoteControlConsentAccepted);
            Assert.False(vm.IsRemoteConsentDialogOpen);
            Assert.False(vm.CanGeneratePairingQr);
            Assert.False(vm.HasPairingQrCode);

            // Turning remote control on before consent opens the security/rules popup and keeps it off until accepted.
            vm.RemoteControlEnabled = true;
            Assert.True(vm.IsRemoteConsentDialogOpen);
            Assert.False(vm.RemoteControlEnabled);
            vm.CancelRemoteConsentCommand.Execute(null);
            Assert.False(vm.IsRemoteConsentDialogOpen);
            Assert.False(vm.RemoteControlEnabled);

            vm.RemoteControlEnabled = true;
            Assert.True(vm.IsRemoteConsentDialogOpen);
            await vm.AcceptRemoteConsentCommand.ExecuteAsync(null);
            Assert.False(vm.IsRemoteConsentDialogOpen);
            Assert.True(vm.RemoteControlConsentAccepted);
            Assert.True(vm.RemoteControlEnabled);
            Assert.True(vm.CanGeneratePairingQr);

            await vm.GeneratePairingQrCommand.ExecuteAsync(null);
            Assert.True(vm.HasPairingQrCode);
            Assert.True(vm.IsQrStageVisible);
            Assert.False(vm.IsPinStageVisible);
            Assert.False(vm.IsPreviewPairingMode);
            Assert.Contains("relay.tundralab.com.br", vm.CurrentPairingQrUri, StringComparison.Ordinal);
            Assert.False(vm.IsPairingPinRevealed); // Hidden until QR is scanned
            vm.RevealPinManuallyCommand.Execute(null);
            Assert.True(vm.IsPairingPinRevealed);
            Assert.False(vm.IsQrStageVisible);
            Assert.True(vm.IsPinStageVisible);
            var firstPin = vm.VerificationPinDisplay;
            Assert.Equal(9, firstPin.Length); // "XXXX XXXX"

            vm.OpenQrZoomCommand.Execute(null);
            Assert.True(vm.IsQrZoomed);
            Assert.NotNull(vm.ZoomedQrBitmap);
            vm.CloseQrZoomCommand.Execute(null);
            Assert.False(vm.IsQrZoomed);

            Assert.False(vm.IsPrivacyDetailsExpanded);
            vm.TogglePrivacyDetailsCommand.Execute(null);
            Assert.True(vm.IsPrivacyDetailsExpanded);

            // Rotating/revoking active code generates a new random 8-digit PIN and resets scan visibility.
            await vm.RotatePairingCodeCommand.ExecuteAsync(null);
            var rotatedPin = vm.VerificationPinDisplay;
            Assert.Equal(9, rotatedPin.Length);
            Assert.NotEqual(firstPin, rotatedPin);
            Assert.False(vm.IsPairingPinRevealed);

            vm.SelectRemoteTabCommand.Execute(null);
            Assert.True(vm.IsRemoteTab);
            Assert.False(vm.IsApiTab);

            vm.RemoteRelayUrl = "http://127.0.0.1:19876";
            vm.RemoteHostName = "Workstation Fedora";
            Assert.True(vm.CanGeneratePairingQr);

            await vm.GeneratePairingQrCommand.ExecuteAsync(null);
            Assert.True(vm.HasPairingQrCode);
            Assert.False(vm.IsPreviewPairingMode);
            Assert.NotNull(vm.PairingQrBitmap);
            Assert.True(vm.HasActivePairingUri);

            // Expiring QR revokes the backend pairing session and shows the retry stage.
            await vm.ExpireAndRevokePairingQrAsync();
            Assert.Null(remoteControl.ActivePairingSession);
            Assert.True(vm.IsPairingQrExpired);
            Assert.True(vm.IsExpiredQrStageVisible);
            Assert.False(vm.IsQrStageVisible);
            Assert.False(vm.HasActivePairingUri);
            Assert.Equal(string.Empty, vm.CurrentPairingQrUri);

            // Regenerating clears the expired state cleanly.
            await vm.GeneratePairingQrCommand.ExecuteAsync(null);
            Assert.NotNull(remoteControl.ActivePairingSession);
            Assert.False(vm.IsPairingQrExpired);
            Assert.True(vm.IsQrStageVisible);
            Assert.StartsWith("custodia://pair?v=1&", vm.CurrentPairingQrUri, StringComparison.Ordinal);
            Assert.StartsWith(RemoteCrypto.ExclusiveQrPrefix, vm.CurrentExclusiveQrToken, StringComparison.Ordinal);
            Assert.True(RemoteCrypto.TryDecodeExclusiveQrToken(vm.CurrentExclusiveQrToken, out var decodedUri));
            Assert.Equal(vm.CurrentPairingQrUri, decodedUri);
            Assert.False(RemoteCrypto.TryDecodeExclusiveQrToken(vm.CurrentExclusiveQrToken + "tamper", out _));

            var pinBeforeDeviceRevoke = remoteControl.ActivePairingSession!.VerificationPin;
            await store.AddOrUpdateDeviceAsync(new RemotePairedDeviceInfo(
                "dev-revoke-test",
                "Test Phone",
                RemoteCrypto.Base64UrlEncode(new byte[32]),
                DateTimeOffset.UtcNow));
            await vm.RevokeAllRemoteDevicesCommand.ExecuteAsync(null);
            Assert.NotNull(remoteControl.ActivePairingSession);
            Assert.NotEqual(pinBeforeDeviceRevoke, remoteControl.ActivePairingSession!.VerificationPin);

            Assert.True(settings.Current.RemoteControlEnabled);
            Assert.Equal("http://127.0.0.1:19876", settings.Current.RemoteRelayUrl);
            Assert.Equal("Workstation Fedora", settings.Current.RemoteHostName);

            loc.SetLanguage("pt-BR");
            Assert.Equal("Acesso pelo celular", loc.Text("SettingsTabRemote"));
            Assert.Equal("API Local", loc.Text("SettingsTabApi"));
            loc.SetLanguage("en-US");
            Assert.Equal("Mobile Access", loc.Text("SettingsTabRemote"));
            Assert.Equal("Local API", loc.Text("SettingsTabApi"));

            vm.ReportInvalidDroppedCredentialsFile();
            Assert.True(vm.IsCredentialsFeedbackError);
            Assert.Contains("JSON", vm.CredentialsFeedbackMessage, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    [AvaloniaFact]
    public async Task PhoneLinkViewModel_DetectsTabletDeviceAndTracksRevoke()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-phonelink-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var settings = new InMemoryRemoteSettingsService();
            var store = new JsonRemoteDeviceStore(Path.Combine(tempRoot, "remote-devices.json"));
            var sync = new RemoteTestSyncService();
            var dispatcher = new RemoteCommandDispatcher(sync, store, NullLogger<RemoteCommandDispatcher>.Instance);
            using var remoteControl = new RemoteControlClientService(
                settings,
                store,
                dispatcher,
                NullLogger<RemoteControlClientService>.Instance);

            var loc = new LocalizationService();
            loc.SetLanguage("pt-BR");
            using var phoneVm = new PhoneLinkViewModel(remoteControl, sync, settings, loc);

            Assert.False(phoneVm.HasPairedDevices);
            Assert.True(RemotePairedDeviceItemViewModel.DetectIsTablet("samsung SM-X716B"));
            Assert.False(RemotePairedDeviceItemViewModel.DetectIsTablet("Google Pixel 9"));

            await store.AddOrUpdateDeviceAsync(new RemotePairedDeviceInfo(
                "tab-1",
                "samsung SM-X716B",
                RemoteCrypto.Base64UrlEncode(new byte[32]),
                DateTimeOffset.UtcNow));
            await store.AddOrUpdateDeviceAsync(new RemotePairedDeviceInfo(
                "phone-1",
                "Samsung Galaxy S24",
                RemoteCrypto.Base64UrlEncode(new byte[32]),
                DateTimeOffset.UtcNow));

            await remoteControl.StartOrRefreshAsync();
            phoneVm.Refresh();
            Assert.True(phoneVm.HasPairedDevices);
            Assert.Equal(2, phoneVm.PairedDeviceCount);
            Assert.True(phoneVm.PairedDevices.Single(d => d.DeviceId == "tab-1").IsTablet);
            Assert.False(phoneVm.PairedDevices.Single(d => d.DeviceId == "phone-1").IsTablet);

            await phoneVm.PairedDevices.Single(d => d.DeviceId == "tab-1").RevokeCommand.ExecuteAsync(null);
            Assert.Equal(1, phoneVm.PairedDeviceCount);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private sealed class InMemoryRemoteSettingsService : IAppSettingsService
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

    private sealed class NoopNotify : IDesktopNotificationService
    {
        public Task NotifyAsync(
            string title,
            string body,
            NotificationUrgency urgency = NotificationUrgency.Normal,
            bool bypassThrottle = false,
            string? targetPath = null) => Task.CompletedTask;
    }

    private sealed class RemoteTestSyncService : IDriveSyncService
    {
        public List<string> TriggeredFolders { get; } = [];
        public int TriggerAllCount { get; private set; }
        public Dictionary<string, bool> PausedStates { get; } = new() { ["f-docs"] = false };

        public List<DriveAccount> Accounts { get; } =
        [
            new()
            {
                Id = "default",
                IsConnected = true,
                DisplayName = "Primary User",
                EmailAddress = "user@example.com",
                Quota = new StorageQuotaInfo
                {
                    UsageBytes = 1024,
                    LimitBytes = 10240
                }
            },
            new()
            {
                Id = "acc_second",
                IsConnected = true,
                DisplayName = "Work Account",
                EmailAddress = "work@example.com",
                Quota = new StorageQuotaInfo
                {
                    UsageBytes = 4096,
                    LimitBytes = 10240
                }
            }
        ];

        public DriveAccount CurrentAccount { get; private set; }

        public RemoteTestSyncService()
        {
            CurrentAccount = Accounts[0];
        }

        public IReadOnlyList<DriveAccount> SavedAccounts => Accounts;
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

        public Task<DriveAccount?> SwitchAccountAsync(string accountId, CancellationToken cancellationToken = default)
        {
            var match = Accounts.FirstOrDefault(a => string.Equals(a.Id, accountId, StringComparison.Ordinal));
            if (match is not null)
            {
                CurrentAccount = match;
            }
            return Task.FromResult(match);
        }
        public Task DisconnectAccountAsync(string? accountId = null, bool deleteFolderConfiguration = false, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeCredentialsFileAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RevokeAllAccountsAndCredentialsAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<DriveAccount?> RefreshAccountInfoAsync(CancellationToken cancellationToken = default) => Task.FromResult<DriveAccount?>(CurrentAccount);

        public Task<IReadOnlyList<LocalSyncFolder>> GetSyncFoldersAsync(CancellationToken cancellationToken = default)
        {
            IReadOnlyList<LocalSyncFolder> list =
            [
                new LocalSyncFolder
                {
                    Id = "f-docs",
                    LocalPath = "/home/user/Documentos",
                    RemoteFolderId = "rem-docs",
                    RemoteFolderName = "Meu Drive/Documentos",
                    Mode = SyncMode.TwoWay,
                    IsPaused = PausedStates["f-docs"]
                }
            ];
            return Task.FromResult(list);
        }

        public Task<LocalSyncFolder> AddSyncFolderAsync(string localPath, string remoteFolderId, string remoteFolderName, SyncMode mode, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task UpdateSyncModeAsync(string folderId, SyncMode mode, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateFolderCustomizationAsync(string folderId, string? customAlias, string? customColorHex, string? customIconKey, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task SetFolderPausedAsync(string folderId, bool isPaused, CancellationToken cancellationToken = default)
        {
            PausedStates[folderId] = isPaused;
            return Task.CompletedTask;
        }

        public Task RemoveSyncFolderAsync(string folderId, CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task TriggerSyncAllAsync(CancellationToken cancellationToken = default)
        {
            TriggerAllCount++;
            return Task.CompletedTask;
        }

        public Task TriggerFolderSyncAsync(string folderId, CancellationToken cancellationToken = default)
        {
            TriggeredFolders.Add(folderId);
            return Task.CompletedTask;
        }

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
    }

    [Fact]
    public async Task RemoteCommandDispatcher_SyncsPreferencesAndHandlesDeviceSelfUnpair()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-remote-pref-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var settings = new InMemoryRemoteSettingsService();
            var store = new JsonRemoteDeviceStore(Path.Combine(tempRoot, "remote-devices.json"));
            var fakeSync = new RemoteTestSyncService();
            var dispatcher = new RemoteCommandDispatcher(fakeSync, store, NullLogger<RemoteCommandDispatcher>.Instance, settings);

            var session = await dispatcher.CreatePairingSessionAsync("https://relay.tundralab.com.br", "Fedora PC");
            var rootSecret = RemoteCrypto.Base64UrlDecode(session.RootSecretBase64);
            var pairKey = RemoteCrypto.DerivePairingEnvelopeKey(rootSecret, session.PairCode, session.VerificationPin);
            var deviceId = "tablet-self-unpair";
            var pairEnv = RemoteCrypto.Encrypt(
                pairKey,
                session.HostId,
                deviceId,
                Guid.NewGuid().ToString("N"),
                JsonSerializer.Serialize(new RemotePairCompleteInnerPayload(session.PairCode, deviceId, "samsung SM-X716B", session.VerificationPin), JsonOptions));

            var pairRes = await dispatcher.CompletePairingAsync(pairEnv, "Fedora PC");
            Assert.True(pairRes.Ok);
            var deviceKey = RemoteCrypto.DeriveDeviceKey(rootSecret, deviceId, session.VerificationPin);

            // Update PC accent and language from mobile
            var prefReq = new RemoteCommandRequest(
                "req-pref-1",
                "settings.preferences.set",
                JsonSerializer.SerializeToElement(new { uiAccent = "emerald", language = "en-US" }));
            var prefEnv = RemoteCrypto.Encrypt(deviceKey, session.HostId, deviceId, Guid.NewGuid().ToString("N"), JsonSerializer.Serialize(prefReq, JsonOptions));
            var prefRes = await dispatcher.HandleCommandAsync(prefEnv, "Fedora PC");
            Assert.True(prefRes.Ok);
            Assert.Equal("emerald", settings.Current.UiAccent);
            Assert.Equal("en-US", settings.Current.Language);

            // Self-unpair removes the device from Desktop store and signals UnpairedDevice
            var unpairReq = new RemoteCommandRequest("req-unpair-1", "device.unpair");
            var unpairEnv = RemoteCrypto.Encrypt(deviceKey, session.HostId, deviceId, Guid.NewGuid().ToString("N"), JsonSerializer.Serialize(unpairReq, JsonOptions));
            var unpairRes = await dispatcher.HandleCommandAsync(unpairEnv, "Fedora PC");
            Assert.True(unpairRes.Ok);
            Assert.True(unpairRes.UnpairedDevice);
            Assert.Empty((await store.GetOrInitializeAsync()).Devices);

            // Validate strict Desktop OAuth JSON helper rejects random/web JSON and accepts valid Desktop OAuth JSON
            var randomJson = Path.Combine(tempRoot, "random.json");
            await File.WriteAllTextAsync(randomJson, """{"name":"my-app","version":"1.0.0"}""");
            Assert.False(AuthCredentialManager.TryValidateDesktopOAuthJson(randomJson, out var randomErr, out _));
            Assert.Equal("missing_installed", randomErr);

            var webJson = Path.Combine(tempRoot, "web.json");
            await File.WriteAllTextAsync(webJson, """{"web":{"client_id":"123.apps.googleusercontent.com","client_secret":"sec"}}""");
            Assert.False(AuthCredentialManager.TryValidateDesktopOAuthJson(webJson, out var webErr, out _));
            Assert.Equal("web_not_supported", webErr);

            var validJson = Path.Combine(tempRoot, "client_secret.json");
            await File.WriteAllTextAsync(validJson, """{"installed":{"client_id":"12345.apps.googleusercontent.com","client_secret":"GOCSPX-secret","auth_uri":"https://accounts.google.com/o/oauth2/auth","token_uri":"https://oauth2.googleapis.com/token","project_id":"custodia-proj"}}""");
            Assert.True(AuthCredentialManager.TryValidateDesktopOAuthJson(validJson, out _, out var projectId));
            Assert.Equal("custodia-proj", projectId);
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
    public async Task RemoteCommandDispatcher_SwitchAccount_CyclesAndTargetsSpecificAccounts()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"custodia-remote-switch-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        try
        {
            var settings = new InMemoryRemoteSettingsService();
            var store = new JsonRemoteDeviceStore(Path.Combine(tempRoot, "remote-devices.json"));
            var fakeSync = new RemoteTestSyncService();
            var dispatcher = new RemoteCommandDispatcher(fakeSync, store, NullLogger<RemoteCommandDispatcher>.Instance, settings);

            var session = await dispatcher.CreatePairingSessionAsync("https://relay.tundralab.com.br", "Fedora PC");
            var rootSecret = RemoteCrypto.Base64UrlDecode(session.RootSecretBase64);
            var pairKey = RemoteCrypto.DerivePairingEnvelopeKey(rootSecret, session.PairCode, session.VerificationPin);
            var deviceId = "phone-account-switch";
            var pairEnv = RemoteCrypto.Encrypt(
                pairKey,
                session.HostId,
                deviceId,
                Guid.NewGuid().ToString("N"),
                JsonSerializer.Serialize(new RemotePairCompleteInnerPayload(session.PairCode, deviceId, "Pixel", session.VerificationPin), JsonOptions));
            Assert.True((await dispatcher.CompletePairingAsync(pairEnv, "Fedora PC")).Ok);
            var deviceKey = RemoteCrypto.DeriveDeviceKey(rootSecret, deviceId, session.VerificationPin);

            async Task<RemoteCommandResponse> SendCommandAsync(RemoteCommandRequest req)
            {
                var reqEnv = RemoteCrypto.Encrypt(deviceKey, session.HostId, deviceId, Guid.NewGuid().ToString("N"), JsonSerializer.Serialize(req, JsonOptions));
                var res = await dispatcher.HandleCommandAsync(reqEnv, "Fedora PC");
                Assert.True(res.Ok, res.Error);
                Assert.NotNull(res.ResponseEnvelope);
                var plain = RemoteCrypto.Decrypt(deviceKey, res.ResponseEnvelope!);
                return JsonSerializer.Deserialize<RemoteCommandResponse>(plain, JsonOptions)!;
            }

            var statusResp = await SendCommandAsync(new RemoteCommandRequest("req-st-1", "status.get"));
            Assert.True(statusResp.Ok);
            var statusPayload = JsonSerializer.Deserialize<RemoteStatusSummary>(((JsonElement)statusResp.Data!).GetRawText(), JsonOptions)!;
            Assert.Equal("user@example.com", statusPayload.AccountEmail);
            Assert.NotNull(statusPayload.Accounts);
            Assert.Equal(2, statusPayload.Accounts!.Count);

            // Next account cycle moves from default to acc_second
            var nextResp = await SendCommandAsync(new RemoteCommandRequest("req-sw-next", "account.switch", JsonSerializer.SerializeToElement(new { accountId = "next" })));
            Assert.True(nextResp.Ok);
            var switchedStatus = JsonSerializer.Deserialize<RemoteStatusSummary>(((JsonElement)nextResp.Data!).GetRawText(), JsonOptions)!;
            Assert.Equal("work@example.com", switchedStatus.AccountEmail);
            Assert.True(switchedStatus.Accounts!.Single(a => a.Id == "acc_second").IsActive);

            // Explicit target moves back to default
            var backResp = await SendCommandAsync(new RemoteCommandRequest("req-sw-back", "account.switch", JsonSerializer.SerializeToElement(new { accountId = "default" })));
            Assert.True(backResp.Ok);
            var backStatus = JsonSerializer.Deserialize<RemoteStatusSummary>(((JsonElement)backResp.Data!).GetRawText(), JsonOptions)!;
            Assert.Equal("user@example.com", backStatus.AccountEmail);
        }
        finally
        {
            if (Directory.Exists(tempRoot))
            {
                Directory.Delete(tempRoot, recursive: true);
            }
        }
    }

    private class StubProxy : DispatchProxy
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
