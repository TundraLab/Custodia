using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Sync;

namespace TundraDrive.Core.Remote;

public sealed record RemoteDispatchResult(
    bool Ok,
    RemoteEncryptedEnvelope? ResponseEnvelope = null,
    string? Error = null,
    bool PairedNewDevice = false,
    string? PairedDeviceName = null,
    bool UnpairedDevice = false);

public sealed class RemoteCommandDispatcher
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan PairingTtl = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan ReplayWindow = TimeSpan.FromMinutes(10);
    private static readonly HashSet<string> ValidAccents = new(StringComparer.OrdinalIgnoreCase)
    {
        "blue", "emerald", "purple", "amber", "rose", "cyan", "system"
    };
    private static readonly HashSet<string> ValidThemes = new(StringComparer.OrdinalIgnoreCase)
    {
        "dark", "light", "system"
    };

    private readonly IDriveSyncService _syncService;
    private readonly IRemoteDeviceStore _deviceStore;
    private readonly ILogger<RemoteCommandDispatcher> _logger;
    private readonly IAppSettingsService? _settingsService;
    private readonly Lock _pairingLock = new();
    private readonly ConcurrentDictionary<string, DateTimeOffset> _seenMessageIds = new(StringComparer.Ordinal);

    private RemotePairingSession? _activePairingSession;

    public RemoteCommandDispatcher(
        IDriveSyncService syncService,
        IRemoteDeviceStore deviceStore,
        ILogger<RemoteCommandDispatcher> logger,
        IAppSettingsService? settingsService = null)
    {
        _syncService = syncService;
        _deviceStore = deviceStore;
        _logger = logger;
        _settingsService = settingsService;
    }

    public RemotePairingSession? ActivePairingSession
    {
        get
        {
            lock (_pairingLock)
            {
                if (_activePairingSession is not null && _activePairingSession.ExpiresAtUtc <= DateTimeOffset.UtcNow)
                {
                    _activePairingSession = null;
                }

                return _activePairingSession;
            }
        }
    }

    public void ClearPairingSession()
    {
        lock (_pairingLock)
        {
            _activePairingSession = null;
        }
    }

    public async Task<RemotePairingSession> CreatePairingSessionAsync(
        string? relayUrl,
        string? hostName,
        CancellationToken cancellationToken = default)
    {
        var hasRelayUrl = !string.IsNullOrWhiteSpace(relayUrl);
        string cleanRelay;
        if (hasRelayUrl)
        {
            if (!RemoteCrypto.TryNormalizeRelayUrls(relayUrl, out var httpBaseUri, out _, out var err) || httpBaseUri is null)
            {
                throw new InvalidOperationException(err ?? "Invalid relay URL.");
            }

            cleanRelay = httpBaseUri.AbsoluteUri.TrimEnd('/');
        }
        else
        {
            cleanRelay = "https://custodia.local/relay";
        }

        var state = await _deviceStore.GetOrInitializeAsync(cancellationToken);
        var cleanHostName = string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName.Trim();
        var pairCode = RemoteCrypto.GenerateRandomTokenUrlSafe(16);
        var rootSecret = RemoteCrypto.GenerateRandomTokenUrlSafe(32);
        var verificationPin = RemoteCrypto.GenerateVerificationPin8();
        var now = DateTimeOffset.UtcNow;
        var qrUri = RemoteCrypto.BuildPairingQrUri(state.HostId, cleanHostName, cleanRelay, pairCode, rootSecret);

        var session = new RemotePairingSession(
            state.HostId,
            cleanHostName,
            cleanRelay,
            pairCode,
            rootSecret,
            verificationPin,
            now,
            now.Add(PairingTtl),
            qrUri,
            IsRelayConfigured: hasRelayUrl);

        lock (_pairingLock)
        {
            _activePairingSession = session;
        }

        return session;
    }

    public async Task<RemoteDispatchResult> CompletePairingAsync(
        RemoteEncryptedEnvelope encryptedRequest,
        string? hostNameOverride = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(encryptedRequest);

        var session = ActivePairingSession;
        if (session is null)
        {
            return new RemoteDispatchResult(false, Error: "No active pairing session or QR code expired.");
        }

        if (!string.Equals(encryptedRequest.HostId, session.HostId, StringComparison.Ordinal))
        {
            return new RemoteDispatchResult(false, Error: "Host ID mismatch.");
        }

        if (!TryClaimMessageId($"pair:{encryptedRequest.DeviceId}:{encryptedRequest.MessageId}"))
        {
            return new RemoteDispatchResult(false, Error: "Duplicate pairing message rejected.");
        }

        RemotePairCompleteInnerPayload? payload;
        var rootSecretBytes = RemoteCrypto.Base64UrlDecode(session.RootSecretBase64);
        try
        {
            var pairingKey = RemoteCrypto.DerivePairingEnvelopeKey(
                rootSecretBytes,
                session.PairCode,
                session.VerificationPin);
            var json = RemoteCrypto.Decrypt(pairingKey, encryptedRequest);
            payload = JsonSerializer.Deserialize<RemotePairCompleteInnerPayload>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to decrypt remote pairing payload (invalid 8-digit PIN or tampered packet).");
            return new RemoteDispatchResult(false, Error: "Invalid 8-digit verification code or tampered pairing payload.");
        }

        if (payload is null ||
            string.IsNullOrWhiteSpace(payload.PairCode) ||
            string.IsNullOrWhiteSpace(payload.DeviceId) ||
            string.IsNullOrWhiteSpace(payload.VerificationPin))
        {
            return new RemoteDispatchResult(false, Error: "Incomplete pairing payload.");
        }

        var expectedCodeBytes = Encoding.UTF8.GetBytes(session.PairCode);
        var actualCodeBytes = Encoding.UTF8.GetBytes(payload.PairCode.Trim());
        var expectedPinBytes = Encoding.UTF8.GetBytes(session.VerificationPin);
        var actualPinBytes = Encoding.UTF8.GetBytes(RemoteCrypto.NormalizeVerificationPin(payload.VerificationPin));
        if (expectedCodeBytes.Length != actualCodeBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(expectedCodeBytes, actualCodeBytes) ||
            expectedPinBytes.Length != actualPinBytes.Length ||
            !CryptographicOperations.FixedTimeEquals(expectedPinBytes, actualPinBytes))
        {
            return new RemoteDispatchResult(false, Error: "Invalid pairing code or 8-digit verification PIN.");
        }

        var cleanDeviceId = payload.DeviceId.Trim();
        var cleanDeviceName = string.IsNullOrWhiteSpace(payload.DeviceName)
            ? "Mobile Device"
            : payload.DeviceName.Trim();

        var deviceKeyBytes = RemoteCrypto.DeriveDeviceKey(rootSecretBytes, cleanDeviceId, session.VerificationPin);
        var deviceKeyB64 = RemoteCrypto.Base64UrlEncode(deviceKeyBytes);
        var now = DateTimeOffset.UtcNow;

        await _deviceStore.AddOrUpdateDeviceAsync(
            new RemotePairedDeviceInfo(cleanDeviceId, cleanDeviceName, deviceKeyB64, now, now),
            cancellationToken);

        ClearPairingSession();

        var effectiveHostName = string.IsNullOrWhiteSpace(hostNameOverride)
            ? session.HostName
            : hostNameOverride.Trim();
        var ack = new RemotePairCompletedAck(true, session.HostId, effectiveHostName, cleanDeviceId, now);
        var responseJson = JsonSerializer.Serialize(ack, JsonOptions);
        var responseEnvelope = RemoteCrypto.Encrypt(
            deviceKeyBytes,
            session.HostId,
            cleanDeviceId,
            Guid.NewGuid().ToString("N"),
            responseJson,
            now);

        return new RemoteDispatchResult(true, responseEnvelope, PairedNewDevice: true, PairedDeviceName: cleanDeviceName);
    }

    public RemoteDispatchResult HandlePairScan(RemoteEncryptedEnvelope encryptedRequest)
    {
        ArgumentNullException.ThrowIfNull(encryptedRequest);

        var session = ActivePairingSession;
        if (session is null)
        {
            return new RemoteDispatchResult(false, Error: "No active pairing session or QR code expired.");
        }

        if (!string.Equals(encryptedRequest.HostId, session.HostId, StringComparison.Ordinal))
        {
            return new RemoteDispatchResult(false, Error: "Host ID mismatch.");
        }

        if (!TryClaimMessageId($"scan:{encryptedRequest.DeviceId}:{encryptedRequest.MessageId}"))
        {
            return new RemoteDispatchResult(false, Error: "Duplicate scan notification ignored.");
        }

        try
        {
            var rootSecretBytes = RemoteCrypto.Base64UrlDecode(session.RootSecretBase64);
            var scanKey = RemoteCrypto.DerivePairingScanKey(rootSecretBytes, session.PairCode);
            var json = RemoteCrypto.Decrypt(scanKey, encryptedRequest);
            var payload = JsonSerializer.Deserialize<RemotePairScanInnerPayload>(json, JsonOptions);
            if (payload is null || string.IsNullOrWhiteSpace(payload.PairCode))
            {
                return new RemoteDispatchResult(false, Error: "Invalid scan payload.");
            }

            var expectedCodeBytes = Encoding.UTF8.GetBytes(session.PairCode);
            var actualCodeBytes = Encoding.UTF8.GetBytes(payload.PairCode.Trim());
            if (expectedCodeBytes.Length != actualCodeBytes.Length ||
                !CryptographicOperations.FixedTimeEquals(expectedCodeBytes, actualCodeBytes))
            {
                return new RemoteDispatchResult(false, Error: "Pairing code mismatch.");
            }

            var cleanName = string.IsNullOrWhiteSpace(payload.DeviceName)
                ? "Mobile Device"
                : payload.DeviceName.Trim();

            lock (_pairingLock)
            {
                if (_activePairingSession is not null &&
                    string.Equals(_activePairingSession.PairCode, session.PairCode, StringComparison.Ordinal))
                {
                    _activePairingSession = _activePairingSession with
                    {
                        HasBeenScanned = true,
                        ScannedByDeviceName = cleanName
                    };
                }
            }

            return new RemoteDispatchResult(true, PairedDeviceName: cleanName);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Rejected invalid pair.scan packet.");
            return new RemoteDispatchResult(false, Error: "Invalid pairing scan notification.");
        }
    }

    public async Task<RemoteDispatchResult> HandleCommandAsync(
        RemoteEncryptedEnvelope encryptedRequest,
        string? hostName = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(encryptedRequest);

        var storeState = await _deviceStore.GetOrInitializeAsync(cancellationToken);
        if (!string.Equals(encryptedRequest.HostId, storeState.HostId, StringComparison.Ordinal))
        {
            return new RemoteDispatchResult(false, Error: "Host ID mismatch.");
        }

        var device = storeState.Devices.FirstOrDefault(
            d => string.Equals(d.DeviceId, encryptedRequest.DeviceId, StringComparison.Ordinal));
        if (device is null)
        {
            return new RemoteDispatchResult(false, Error: "Device is not paired or was revoked.");
        }

        if (!TryClaimMessageId($"cmd:{device.DeviceId}:{encryptedRequest.MessageId}"))
        {
            return new RemoteDispatchResult(false, Error: "Duplicate command message rejected.");
        }

        byte[] deviceKey;
        RemoteCommandRequest? request;
        try
        {
            deviceKey = RemoteCrypto.Base64UrlDecode(device.KeyBase64);
            var json = RemoteCrypto.Decrypt(deviceKey, encryptedRequest);
            request = JsonSerializer.Deserialize<RemoteCommandRequest>(json, JsonOptions);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to decrypt remote command from device '{DeviceId}'.", device.DeviceId);
            return new RemoteDispatchResult(false, Error: "Invalid or tampered command envelope.");
        }

        if (request is null || string.IsNullOrWhiteSpace(request.Command))
        {
            var invalidResp = new RemoteCommandResponse(
                request?.RequestId ?? string.Empty,
                false,
                Error: "Invalid command request.",
                RespondedAtUtc: DateTimeOffset.UtcNow);
            return new RemoteDispatchResult(
                true,
                RemoteCrypto.Encrypt(
                    deviceKey,
                    storeState.HostId,
                    device.DeviceId,
                    Guid.NewGuid().ToString("N"),
                    JsonSerializer.Serialize(invalidResp, JsonOptions)));
        }

        var isSelfUnpair = string.Equals(request.Command.Trim(), "device.unpair", StringComparison.OrdinalIgnoreCase);
        if (!isSelfUnpair)
        {
            await _deviceStore.TouchDeviceLastSeenAsync(device.DeviceId, DateTimeOffset.UtcNow, cancellationToken);
        }

        var commandResponse = await ExecuteCommandAsync(
            storeState.HostId,
            string.IsNullOrWhiteSpace(hostName) ? Environment.MachineName : hostName.Trim(),
            device.DeviceId,
            request,
            cancellationToken);

        var encryptedResponse = RemoteCrypto.Encrypt(
            deviceKey,
            storeState.HostId,
            device.DeviceId,
            Guid.NewGuid().ToString("N"),
            JsonSerializer.Serialize(commandResponse, JsonOptions),
            commandResponse.RespondedAtUtc);

        return new RemoteDispatchResult(true, encryptedResponse, UnpairedDevice: isSelfUnpair && commandResponse.Ok);
    }

    private async Task<RemoteCommandResponse> ExecuteCommandAsync(
        string hostId,
        string hostName,
        string callerDeviceId,
        RemoteCommandRequest request,
        CancellationToken cancellationToken)
    {
        var now = DateTimeOffset.UtcNow;
        var command = request.Command.Trim().ToLowerInvariant();

        try
        {
            switch (command)
            {
                case "ping":
                    return new RemoteCommandResponse(
                        request.RequestId,
                        true,
                        new { pong = true, serverTimeUtc = now },
                        RespondedAtUtc: now);

                case "status.get":
                {
                    var summary = await BuildStatusSummaryAsync(hostId, hostName, now, cancellationToken);
                    return new RemoteCommandResponse(request.RequestId, true, summary, RespondedAtUtc: now);
                }

                case "account.switch":
                {
                    var requestedAccountId = ExtractStringParam(request.Payload, "accountId");
                    var connectedAccounts = _syncService.SavedAccounts
                        .Where(a => a.IsConnected)
                        .ToList();

                    if (connectedAccounts.Count == 0)
                    {
                        return new RemoteCommandResponse(
                            request.RequestId,
                            false,
                            Error: "No connected Google account available to switch.",
                            RespondedAtUtc: now);
                    }

                    string targetAccountId;
                    if (string.IsNullOrWhiteSpace(requestedAccountId) ||
                        string.Equals(requestedAccountId, "next", StringComparison.OrdinalIgnoreCase))
                    {
                        var currentIndex = connectedAccounts.FindIndex(a =>
                            string.Equals(a.Id, _syncService.CurrentAccount.Id, StringComparison.Ordinal));
                        var nextIndex = currentIndex >= 0
                            ? (currentIndex + 1) % connectedAccounts.Count
                            : 0;
                        targetAccountId = connectedAccounts[nextIndex].Id;
                    }
                    else
                    {
                        var match = connectedAccounts.FirstOrDefault(a =>
                            string.Equals(a.Id, requestedAccountId, StringComparison.Ordinal));
                        if (match is null)
                        {
                            return new RemoteCommandResponse(
                                request.RequestId,
                                false,
                                Error: "Requested account was not found.",
                                RespondedAtUtc: now);
                        }

                        targetAccountId = match.Id;
                    }

                    if (!string.Equals(targetAccountId, _syncService.CurrentAccount.Id, StringComparison.Ordinal))
                    {
                        await _syncService.SwitchAccountAsync(targetAccountId, cancellationToken);
                    }

                    var summary = await BuildStatusSummaryAsync(hostId, hostName, now, cancellationToken);
                    return new RemoteCommandResponse(request.RequestId, true, summary, RespondedAtUtc: now);
                }

                case "folders.list":
                {
                    var folders = await _syncService.GetSyncFoldersAsync(cancellationToken);
                    var list = folders.Select(f => new RemoteFolderSummary(
                        f.Id,
                        f.EffectiveDisplayName,
                        f.RemoteFolderName,
                        f.Mode.ToString(),
                        f.State.ToString(),
                        f.IsPaused,
                        f.LastSyncedAtUtc,
                        f.LastErrorMessage)).ToList();

                    return new RemoteCommandResponse(request.RequestId, true, list, RespondedAtUtc: now);
                }

                case "sync.trigger_all":
                {
                    if (!_syncService.CurrentAccount.IsConnected)
                    {
                        return new RemoteCommandResponse(
                            request.RequestId,
                            false,
                            Error: "Google account is not connected on host.",
                            RespondedAtUtc: now);
                    }

                    if (!_syncService.IsOnline)
                    {
                        return new RemoteCommandResponse(
                            request.RequestId,
                            false,
                            Error: "Host is offline.",
                            RespondedAtUtc: now);
                    }

                    var alreadyRunning = _syncService.IsSyncRunning;
                    if (!alreadyRunning)
                    {
                        _ = Task.Run(async () =>
                        {
                            try
                            {
                                await _syncService.TriggerSyncAllAsync(CancellationToken.None);
                            }
                            catch (Exception ex)
                            {
                                _logger.LogWarning(ex, "Remote-triggered sync all failed.");
                            }
                        }, CancellationToken.None);
                    }

                    return new RemoteCommandResponse(
                        request.RequestId,
                        true,
                        new { accepted = true, alreadyRunning },
                        RespondedAtUtc: now);
                }

                case "sync.trigger_folder":
                {
                    var folderId = ExtractStringParam(request.Payload, "folderId");
                    if (string.IsNullOrWhiteSpace(folderId))
                    {
                        return new RemoteCommandResponse(request.RequestId, false, Error: "folderId is required.", RespondedAtUtc: now);
                    }

                    var folders = await _syncService.GetSyncFoldersAsync(cancellationToken);
                    var target = folders.FirstOrDefault(f => string.Equals(f.Id, folderId, StringComparison.Ordinal));
                    if (target is null)
                    {
                        return new RemoteCommandResponse(request.RequestId, false, Error: "Folder not found.", RespondedAtUtc: now);
                    }

                    if (target.IsPaused)
                    {
                        return new RemoteCommandResponse(request.RequestId, false, Error: "Folder sync is paused.", RespondedAtUtc: now);
                    }

                    _ = Task.Run(async () =>
                    {
                        try
                        {
                            await _syncService.TriggerFolderSyncAsync(folderId, CancellationToken.None);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogWarning(ex, "Remote-triggered folder sync failed for '{FolderId}'.", folderId);
                        }
                    }, CancellationToken.None);

                    return new RemoteCommandResponse(
                        request.RequestId,
                        true,
                        new { accepted = true, folderId },
                        RespondedAtUtc: now);
                }

                case "folders.pause":
                case "folders.resume":
                {
                    var folderId = ExtractStringParam(request.Payload, "folderId");
                    if (string.IsNullOrWhiteSpace(folderId))
                    {
                        return new RemoteCommandResponse(request.RequestId, false, Error: "folderId is required.", RespondedAtUtc: now);
                    }

                    var folders = await _syncService.GetSyncFoldersAsync(cancellationToken);
                    if (!folders.Any(f => string.Equals(f.Id, folderId, StringComparison.Ordinal)))
                    {
                        return new RemoteCommandResponse(request.RequestId, false, Error: "Folder not found.", RespondedAtUtc: now);
                    }

                    var pause = command == "folders.pause";
                    await _syncService.SetFolderPausedAsync(folderId, pause, cancellationToken);
                    return new RemoteCommandResponse(
                        request.RequestId,
                        true,
                        new { folderId, isPaused = pause },
                        RespondedAtUtc: now);
                }

                case "transfers.list":
                {
                    // Pack up to 150 recent transfers while keeping the encrypted relay frame safely under 64 KB.
                    var snapshot = _syncService.GetTransferQueueSnapshot();
                    var transfers = new List<RemoteTransferSummary>(Math.Min(snapshot.Count, 150));
                    var estimatedBytes = 128;
                    foreach (var t in snapshot)
                    {
                        if (transfers.Count >= 150)
                        {
                            break;
                        }

                        var item = new RemoteTransferSummary(
                            t.Id,
                            t.FileName ?? string.Empty,
                            t.Direction.ToString(),
                            t.Status.ToString(),
                            t.TransferredBytes,
                            t.TotalBytes,
                            t.ErrorMessage);
                        var itemEstimate = 140 + (t.FileName?.Length ?? 0) * 2 + (t.ErrorMessage?.Length ?? 0) * 2;
                        if (transfers.Count > 0 && estimatedBytes + itemEstimate > 38_000)
                        {
                            break;
                        }

                        transfers.Add(item);
                        estimatedBytes += itemEstimate;
                    }

                    return new RemoteCommandResponse(request.RequestId, true, transfers, RespondedAtUtc: now);
                }

                case "device.unpair":
                {
                    await _deviceStore.RemoveDeviceAsync(callerDeviceId, cancellationToken);
                    return new RemoteCommandResponse(
                        request.RequestId,
                        true,
                        new { unpaired = true, deviceId = callerDeviceId },
                        RespondedAtUtc: now);
                }

                case "settings.preferences.set":
                {
                    if (_settingsService is null)
                    {
                        return new RemoteCommandResponse(
                            request.RequestId,
                            false,
                            Error: "Settings service unavailable on host.",
                            RespondedAtUtc: now);
                    }

                    var accent = ExtractStringParam(request.Payload, "uiAccent");
                    var language = ExtractStringParam(request.Payload, "language");
                    var theme = ExtractStringParam(request.Payload, "uiTheme");
                    var current = _settingsService.Current;
                    var copyJson = JsonSerializer.Serialize(current);
                    var updated = JsonSerializer.Deserialize<Models.AppSettings>(copyJson) ?? new Models.AppSettings();
                    var changed = false;

                    if (!string.IsNullOrWhiteSpace(accent) && ValidAccents.Contains(accent.Trim()))
                    {
                        var normalizedAccent = accent.Trim().ToLowerInvariant();
                        if (!string.Equals(updated.UiAccent, normalizedAccent, StringComparison.OrdinalIgnoreCase))
                        {
                            updated.UiAccent = normalizedAccent;
                            changed = true;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(theme) && ValidThemes.Contains(theme.Trim()))
                    {
                        var normalizedTheme = theme.Trim().ToLowerInvariant();
                        if (!string.Equals(updated.UiTheme, normalizedTheme, StringComparison.OrdinalIgnoreCase))
                        {
                            updated.UiTheme = normalizedTheme;
                            changed = true;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(language))
                    {
                        var normalizedLang = language.Trim().StartsWith("en", StringComparison.OrdinalIgnoreCase)
                            ? "en-US"
                            : "pt-BR";
                        if (!string.Equals(updated.Language, normalizedLang, StringComparison.OrdinalIgnoreCase))
                        {
                            updated.Language = normalizedLang;
                            changed = true;
                        }
                    }

                    if (changed)
                    {
                        await _settingsService.SaveAsync(updated, cancellationToken);
                    }

                    return new RemoteCommandResponse(
                        request.RequestId,
                        true,
                        new { uiAccent = updated.UiAccent, language = updated.Language, uiTheme = updated.UiTheme },
                        RespondedAtUtc: now);
                }

                default:
                    return new RemoteCommandResponse(
                        request.RequestId,
                        false,
                        Error: $"Unsupported command '{request.Command}'.",
                        RespondedAtUtc: now);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Remote command '{Command}' execution failed.", request.Command);
            return new RemoteCommandResponse(request.RequestId, false, Error: ex.Message, RespondedAtUtc: DateTimeOffset.UtcNow);
        }
    }

    private async Task<RemoteStatusSummary> BuildStatusSummaryAsync(
        string hostId,
        string hostName,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var folders = await _syncService.GetSyncFoldersAsync(cancellationToken);
        var stats = _syncService.GetTransferQueueStats();
        var account = _syncService.CurrentAccount;
        var pendingCount = Math.Max(
            0,
            stats.TotalCount - stats.ActiveCount - stats.CompletedCount - stats.FailedCount - stats.CancelledCount);

        var accounts = _syncService.SavedAccounts
            .Where(a => a.IsConnected)
            .Select(a =>
            {
                var isActive = string.Equals(a.Id, account.Id, StringComparison.Ordinal);
                var effectiveQuota = isActive ? account.Quota : a.Quota;
                return new RemoteAccountSummary(
                    a.Id,
                    isActive && !string.IsNullOrWhiteSpace(account.EmailAddress) ? account.EmailAddress : a.EmailAddress,
                    isActive && !string.IsNullOrWhiteSpace(account.DisplayName) ? account.DisplayName : a.DisplayName,
                    effectiveQuota.UsageBytes,
                    effectiveQuota.LimitBytes,
                    isActive,
                    a.IsConnected);
            })
            .ToList();

        if (account.IsConnected &&
            !string.IsNullOrWhiteSpace(account.Id) &&
            accounts.All(a => !string.Equals(a.Id, account.Id, StringComparison.Ordinal)))
        {
            accounts.Insert(0, new RemoteAccountSummary(
                account.Id,
                account.EmailAddress,
                account.DisplayName,
                account.Quota.UsageBytes,
                account.Quota.LimitBytes,
                IsActive: true,
                IsConnected: account.IsConnected));
        }

        return new RemoteStatusSummary(
            hostId,
            hostName,
            _syncService.IsOnline,
            _syncService.IsSyncRunning,
            account.IsConnected,
            account.EmailAddress,
            account.Quota.UsageBytes,
            account.Quota.LimitBytes,
            folders.Count,
            folders.Count(f => f.IsPaused),
            folders.Count(f => !string.IsNullOrWhiteSpace(f.LastErrorMessage)),
            stats.ActiveCount,
            pendingCount,
            stats.FailedCount,
            now,
            _settingsService?.Current.UiAccent ?? "blue",
            _settingsService?.Current.Language ?? "pt-BR",
            _settingsService?.Current.UiTheme ?? "dark",
            accounts);
    }

    private static string? ExtractStringParam(JsonElement? payload, string propertyName)
    {
        if (payload is not { ValueKind: JsonValueKind.Object } obj)
        {
            return null;
        }

        if (obj.TryGetProperty(propertyName, out var prop) && prop.ValueKind == JsonValueKind.String)
        {
            return prop.GetString()?.Trim();
        }

        return null;
    }

    private bool TryClaimMessageId(string key)
    {
        var now = DateTimeOffset.UtcNow;
        if (_seenMessageIds.Count > 256)
        {
            foreach (var entry in _seenMessageIds)
            {
                if (now - entry.Value > ReplayWindow)
                {
                    _seenMessageIds.TryRemove(entry.Key, out _);
                }
            }
        }

        return _seenMessageIds.TryAdd(key, now);
    }
}
