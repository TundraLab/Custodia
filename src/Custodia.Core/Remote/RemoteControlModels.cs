using System.Text.Json;

namespace TundraDrive.Core.Remote;

public enum RemoteConnectionState
{
    Disabled = 0,
    MissingRelayUrl = 1,
    Connecting = 2,
    Connected = 3,
    Reconnecting = 4,
    Error = 5
}

public sealed record RemotePairedDeviceInfo(
    string DeviceId,
    string DeviceName,
    string KeyBase64,
    DateTimeOffset PairedAtUtc,
    DateTimeOffset? LastSeenAtUtc = null);

public sealed class RemoteDevicesStoreState
{
    public string HostId { get; set; } = string.Empty;
    public string HostAuthSecretBase64 { get; set; } = string.Empty;
    public List<RemotePairedDeviceInfo> Devices { get; set; } = [];
}

public sealed record RemotePairingSession(
    string HostId,
    string HostName,
    string RelayUrl,
    string PairCode,
    string RootSecretBase64,
    string VerificationPin,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string QrUri,
    bool IsRelayConfigured = true,
    bool HasBeenScanned = false,
    string? ScannedByDeviceName = null);

public sealed record RemotePairScanInnerPayload(
    string PairCode,
    string DeviceName,
    DateTimeOffset ScannedAtUtc);

public sealed record RemoteEncryptedEnvelope(
    int V,
    string HostId,
    string DeviceId,
    string MessageId,
    string NonceB64,
    string CiphertextB64,
    string TagB64,
    DateTimeOffset SentAtUtc);

public sealed record RemotePairCompleteInnerPayload(
    string PairCode,
    string DeviceId,
    string DeviceName,
    string VerificationPin);

public sealed record RemotePairCompletedAck(
    bool Paired,
    string HostId,
    string HostName,
    string DeviceId,
    DateTimeOffset PairedAtUtc);

public sealed record RemoteCommandRequest(
    string RequestId,
    string Command,
    JsonElement? Payload = null);

public sealed record RemoteCommandResponse(
    string RequestId,
    bool Ok,
    object? Data = null,
    string? Error = null,
    DateTimeOffset RespondedAtUtc = default);

public sealed record RemoteAccountSummary(
    string Id,
    string Email,
    string DisplayName,
    long QuotaUsedBytes,
    long QuotaTotalBytes,
    bool IsActive,
    bool IsConnected);

public sealed record RemoteStatusSummary(
    string HostId,
    string HostName,
    bool IsOnline,
    bool IsSyncRunning,
    bool IsAccountConnected,
    string AccountEmail,
    long QuotaUsedBytes,
    long QuotaTotalBytes,
    int FolderCount,
    int PausedFolderCount,
    int ErrorFolderCount,
    int ActiveTransfersCount,
    int PendingTransfersCount,
    int FailedTransfersCount,
    DateTimeOffset ServerTimeUtc,
    string UiAccent = "blue",
    string Language = "pt-BR",
    string UiTheme = "dark",
    IReadOnlyList<RemoteAccountSummary>? Accounts = null);

public sealed record RemoteFolderSummary(
    string Id,
    string Name,
    string RemoteFolderName,
    string SyncMode,
    string SyncState,
    bool IsPaused,
    DateTimeOffset? LastSyncedAtUtc,
    string? LastErrorMessage);

public sealed record RemoteTransferSummary(
    string Id,
    string FileName,
    string Direction,
    string Status,
    long BytesTransferred,
    long TotalBytes,
    string? ErrorMessage);

public sealed class RemoteRelayWireFrame
{
    public string Type { get; set; } = string.Empty;
    public string? HostId { get; set; }
    public string? HostName { get; set; }
    public string? DeviceId { get; set; }
    public string? PairCodeHash { get; set; }
    public DateTimeOffset? ExpiresAtUtc { get; set; }
    public long? TimestampUnix { get; set; }
    public string? HostAuthSignature { get; set; }
    public RemoteEncryptedEnvelope? Envelope { get; set; }
    public string? Error { get; set; }
}
