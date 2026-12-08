using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Models;

namespace TundraDrive.Core.Remote;

public interface IRemoteControlService : IDisposable
{
    RemoteConnectionState State { get; }
    string? LastError { get; }
    RemotePairingSession? ActivePairingSession { get; }
    IReadOnlyList<RemotePairedDeviceInfo> PairedDevices { get; }

    event EventHandler? StateChanged;
    event EventHandler? DevicesChanged;
    event EventHandler<string>? PairingQrScanned;
    event EventHandler<string>? PairingCompleted;

    Task StartOrRefreshAsync(CancellationToken cancellationToken = default);
    Task<RemotePairingSession> GeneratePairingSessionAsync(CancellationToken cancellationToken = default);
    Task ClearPairingSessionAsync(CancellationToken cancellationToken = default);
    Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken cancellationToken = default);
    Task RevokeAllDevicesAsync(CancellationToken cancellationToken = default);
}

public sealed class RemoteControlClientService : IRemoteControlService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(25);
    private static readonly int[] ReconnectBackoffSeconds = [2, 5, 15, 30];

    private readonly IAppSettingsService _settingsService;
    private readonly IRemoteDeviceStore _deviceStore;
    private readonly RemoteCommandDispatcher _dispatcher;
    private readonly ILogger<RemoteControlClientService> _logger;
    private readonly SemaphoreSlim _lifecycleGate = new(1, 1);
    private readonly SemaphoreSlim _sendLock = new(1, 1);

    private CancellationTokenSource? _workerCts;
    private Task? _workerTask;
    private ClientWebSocket? _activeSocket;
    private string? _activeRelayWsUrl;
    private IReadOnlyList<RemotePairedDeviceInfo> _pairedDevicesSnapshot = [];
    private int _disposed;

    public RemoteControlClientService(
        IAppSettingsService settingsService,
        IRemoteDeviceStore deviceStore,
        RemoteCommandDispatcher dispatcher,
        ILogger<RemoteControlClientService> logger)
    {
        _settingsService = settingsService;
        _deviceStore = deviceStore;
        _dispatcher = dispatcher;
        _logger = logger;
        _settingsService.SettingsChanged += OnSettingsChanged;
    }

    public RemoteConnectionState State { get; private set; } = RemoteConnectionState.Disabled;
    public string? LastError { get; private set; }
    public RemotePairingSession? ActivePairingSession => _dispatcher.ActivePairingSession;
    public IReadOnlyList<RemotePairedDeviceInfo> PairedDevices => _pairedDevicesSnapshot;

    public event EventHandler? StateChanged;
    public event EventHandler? DevicesChanged;
    public event EventHandler<string>? PairingQrScanned;
    public event EventHandler<string>? PairingCompleted;

    public async Task StartOrRefreshAsync(CancellationToken cancellationToken = default)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await RefreshDevicesSnapshotLockedAsync(cancellationToken);

            var settings = _settingsService.Current;
            if (!settings.RemoteControlEnabled)
            {
                await StopWorkerLockedAsync();
                _dispatcher.ClearPairingSession();
                SetState(RemoteConnectionState.Disabled, null);
                return;
            }

            var effectiveRelayUrl = RemoteCrypto.ResolveRelayUrl(settings.RemoteRelayUrl);
            if (!RemoteCrypto.TryNormalizeRelayUrls(effectiveRelayUrl, out _, out var wsUri, out var urlError) ||
                wsUri is null)
            {
                await StopWorkerLockedAsync();
                _dispatcher.ClearPairingSession();
                SetState(RemoteConnectionState.Error, urlError);
                return;
            }

            var targetWsEndpoint = $"{wsUri.AbsoluteUri.TrimEnd('/')}/ws/host";
            if (_workerTask is { IsCompleted: false } &&
                string.Equals(_activeRelayWsUrl, targetWsEndpoint, StringComparison.Ordinal))
            {
                return;
            }

            await StopWorkerLockedAsync();
            _activeRelayWsUrl = targetWsEndpoint;
            _workerCts = new CancellationTokenSource();
            var ct = _workerCts.Token;
            SetState(RemoteConnectionState.Connecting, null);
            _workerTask = Task.Run(() => RunConnectionLoopAsync(targetWsEndpoint, ct), CancellationToken.None);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    public async Task<RemotePairingSession> GeneratePairingSessionAsync(CancellationToken cancellationToken = default)
    {
        var settings = _settingsService.Current;
        var session = await _dispatcher.CreatePairingSessionAsync(
            RemoteCrypto.ResolveRelayUrl(settings.RemoteRelayUrl),
            settings.RemoteHostName,
            cancellationToken);

        await TryRegisterPairingOnSocketAsync(session, cancellationToken);
        StateChanged?.Invoke(this, EventArgs.Empty);
        return session;
    }

    public Task ClearPairingSessionAsync(CancellationToken cancellationToken = default)
    {
        _dispatcher.ClearPairingSession();
        StateChanged?.Invoke(this, EventArgs.Empty);
        return Task.CompletedTask;
    }

    public async Task<bool> RevokeDeviceAsync(string deviceId, CancellationToken cancellationToken = default)
    {
        var removed = await _deviceStore.RemoveDeviceAsync(deviceId, cancellationToken);
        if (removed)
        {
            await RotateOrClearActivePairingOnRevokeAsync(cancellationToken);
            await RefreshDevicesSnapshotAsync(cancellationToken);
        }

        return removed;
    }

    public async Task RevokeAllDevicesAsync(CancellationToken cancellationToken = default)
    {
        await _deviceStore.RemoveAllDevicesAsync(cancellationToken);
        await RotateOrClearActivePairingOnRevokeAsync(cancellationToken);
        await RefreshDevicesSnapshotAsync(cancellationToken);
    }

    private async Task RotateOrClearActivePairingOnRevokeAsync(CancellationToken cancellationToken)
    {
        if (_dispatcher.ActivePairingSession is null)
        {
            return;
        }

        if (!_settingsService.Current.RemoteControlEnabled)
        {
            _dispatcher.ClearPairingSession();
            return;
        }

        var rotated = await _dispatcher.CreatePairingSessionAsync(
            RemoteCrypto.ResolveRelayUrl(_settingsService.Current.RemoteRelayUrl),
            _settingsService.Current.RemoteHostName,
            cancellationToken);
        await TryRegisterPairingOnSocketAsync(rotated, cancellationToken);
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    internal async Task HandleWireFrameAsync(
        RemoteRelayWireFrame frame,
        Func<RemoteRelayWireFrame, Task> sendFrameAsync,
        CancellationToken cancellationToken)
    {
        if (frame is null || string.IsNullOrWhiteSpace(frame.Type))
        {
            return;
        }

        switch (frame.Type.Trim().ToLowerInvariant())
        {
            case "ping":
                await sendFrameAsync(new RemoteRelayWireFrame
                {
                    Type = "pong",
                    HostId = frame.HostId
                });
                break;

            case "pong":
                break;

            case "pair.scan":
            {
                if (frame.Envelope is null)
                {
                    return;
                }

                var scanResult = _dispatcher.HandlePairScan(frame.Envelope);
                if (scanResult.Ok)
                {
                    var scannerName = scanResult.PairedDeviceName ?? "Mobile Device";
                    PairingQrScanned?.Invoke(this, scannerName);
                    StateChanged?.Invoke(this, EventArgs.Empty);
                    await sendFrameAsync(new RemoteRelayWireFrame
                    {
                        Type = "pair.scan.ack",
                        HostId = frame.Envelope.HostId,
                        DeviceId = frame.Envelope.DeviceId
                    });
                }
                break;
            }

            case "pair.request":
            {
                if (frame.Envelope is null)
                {
                    return;
                }

                var result = await _dispatcher.CompletePairingAsync(
                    frame.Envelope,
                    _settingsService.Current.RemoteHostName,
                    cancellationToken);

                if (result.Ok && result.ResponseEnvelope is not null)
                {
                    await RefreshDevicesSnapshotAsync(cancellationToken);
                    await sendFrameAsync(new RemoteRelayWireFrame
                    {
                        Type = "pair.response",
                        HostId = result.ResponseEnvelope.HostId,
                        DeviceId = result.ResponseEnvelope.DeviceId,
                        Envelope = result.ResponseEnvelope
                    });
                    if (result.PairedNewDevice)
                    {
                        PairingCompleted?.Invoke(this, result.PairedDeviceName ?? "Mobile Device");
                    }
                }
                else
                {
                    await sendFrameAsync(new RemoteRelayWireFrame
                    {
                        Type = "pair.response",
                        HostId = frame.Envelope.HostId,
                        DeviceId = frame.Envelope.DeviceId,
                        Error = result.Error ?? "Pairing rejected."
                    });
                }

                break;
            }

            case "command.request":
            {
                if (frame.Envelope is null)
                {
                    return;
                }

                var result = await _dispatcher.HandleCommandAsync(
                    frame.Envelope,
                    _settingsService.Current.RemoteHostName,
                    cancellationToken);

                if (result.ResponseEnvelope is not null)
                {
                    if (result.UnpairedDevice)
                    {
                        await RefreshDevicesSnapshotAsync(cancellationToken);
                    }
                    await sendFrameAsync(new RemoteRelayWireFrame
                    {
                        Type = "command.response",
                        HostId = result.ResponseEnvelope.HostId,
                        DeviceId = result.ResponseEnvelope.DeviceId,
                        Envelope = result.ResponseEnvelope
                    });
                }
                else if (!result.Ok)
                {
                    await sendFrameAsync(new RemoteRelayWireFrame
                    {
                        Type = "command.response",
                        HostId = frame.Envelope.HostId,
                        DeviceId = frame.Envelope.DeviceId,
                        Error = result.Error ?? "Command rejected."
                    });
                }

                break;
            }
        }
    }

    private async Task RunConnectionLoopAsync(string wsEndpoint, CancellationToken cancellationToken)
    {
        var attempt = 0;
        while (!cancellationToken.IsCancellationRequested)
        {
            using var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(20);

            try
            {
                SetState(attempt == 0 ? RemoteConnectionState.Connecting : RemoteConnectionState.Reconnecting, LastError);
                await ws.ConnectAsync(new Uri(wsEndpoint), cancellationToken);
                _activeSocket = ws;

                var state = await _deviceStore.GetOrInitializeAsync(cancellationToken);
                var nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                var authSecret = RemoteCrypto.Base64UrlDecode(state.HostAuthSecretBase64);
                var sig = RemoteCrypto.ComputeHostRelayAuthSignature(authSecret, state.HostId, nowUnix);
                var hostName = string.IsNullOrWhiteSpace(_settingsService.Current.RemoteHostName)
                    ? Environment.MachineName
                    : _settingsService.Current.RemoteHostName.Trim();

                await SendFrameOnSocketAsync(ws, new RemoteRelayWireFrame
                {
                    Type = "host.hello",
                    HostId = state.HostId,
                    HostName = hostName,
                    TimestampUnix = nowUnix,
                    HostAuthSignature = sig
                }, cancellationToken);

                if (_dispatcher.ActivePairingSession is { } activePair)
                {
                    await TryRegisterPairingOnSocketAsync(activePair, cancellationToken);
                }

                attempt = 0;
                SetState(RemoteConnectionState.Connected, null);

                using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                var heartbeatTask = RunHeartbeatAsync(ws, state.HostId, linkedCts.Token);
                try
                {
                    await ReceiveLoopAsync(ws, linkedCts.Token);
                }
                finally
                {
                    linkedCts.Cancel();
                    try
                    {
                        await heartbeatTask;
                    }
                    catch
                    {
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Remote relay connection interrupted.");
                if (!cancellationToken.IsCancellationRequested)
                {
                    var delaySeconds = ReconnectBackoffSeconds[Math.Min(attempt, ReconnectBackoffSeconds.Length - 1)];
                    attempt++;
                    SetState(RemoteConnectionState.Reconnecting, ex.Message);
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(delaySeconds), cancellationToken);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                }
            }
            finally
            {
                if (ReferenceEquals(_activeSocket, ws))
                {
                    _activeSocket = null;
                }
            }
        }
    }

    private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken cancellationToken)
    {
        var buffer = new byte[16 * 1024];
        using var messageBuffer = new MemoryStream();

        while (ws.State == WebSocketState.Open && !cancellationToken.IsCancellationRequested)
        {
            messageBuffer.SetLength(0);
            ValueWebSocketReceiveResult result;
            do
            {
                result = await ws.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    return;
                }

                if (result.Count > 0)
                {
                    messageBuffer.Write(buffer, 0, result.Count);
                }

                if (messageBuffer.Length > 256 * 1024)
                {
                    throw new InvalidOperationException("Remote frame exceeded maximum allowed size.");
                }
            }
            while (!result.EndOfMessage);

            if (result.MessageType != WebSocketMessageType.Text || messageBuffer.Length == 0)
            {
                continue;
            }

            var json = Encoding.UTF8.GetString(messageBuffer.GetBuffer(), 0, (int)messageBuffer.Length);
            var frame = JsonSerializer.Deserialize<RemoteRelayWireFrame>(json, JsonOptions);
            if (frame is not null)
            {
                await HandleWireFrameAsync(
                    frame,
                    outbound => SendFrameOnSocketAsync(ws, outbound, cancellationToken),
                    cancellationToken);
            }
        }
    }

    private async Task RunHeartbeatAsync(ClientWebSocket ws, string hostId, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested && ws.State == WebSocketState.Open)
        {
            await Task.Delay(HeartbeatInterval, cancellationToken);
            if (ws.State != WebSocketState.Open)
            {
                break;
            }

            await SendFrameOnSocketAsync(ws, new RemoteRelayWireFrame
            {
                Type = "ping",
                HostId = hostId
            }, cancellationToken);
        }
    }

    private async Task TryRegisterPairingOnSocketAsync(RemotePairingSession session, CancellationToken cancellationToken)
    {
        var ws = _activeSocket;
        if (ws is null || ws.State != WebSocketState.Open)
        {
            return;
        }

        try
        {
            await SendFrameOnSocketAsync(ws, new RemoteRelayWireFrame
            {
                Type = "host.pair.register",
                HostId = session.HostId,
                HostName = session.HostName,
                PairCodeHash = RemoteCrypto.Sha256Hex(session.PairCode),
                ExpiresAtUtc = session.ExpiresAtUtc
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not register pairing session on active relay socket.");
        }
    }

    private async Task SendFrameOnSocketAsync(
        ClientWebSocket ws,
        RemoteRelayWireFrame frame,
        CancellationToken cancellationToken)
    {
        var json = JsonSerializer.Serialize(frame, JsonOptions);
        var bytes = Encoding.UTF8.GetBytes(json);

        await _sendLock.WaitAsync(cancellationToken);
        try
        {
            if (ws.State == WebSocketState.Open)
            {
                await ws.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
            }
        }
        finally
        {
            _sendLock.Release();
        }
    }

    private async Task RefreshDevicesSnapshotAsync(CancellationToken cancellationToken)
    {
        await _lifecycleGate.WaitAsync(cancellationToken);
        try
        {
            await RefreshDevicesSnapshotLockedAsync(cancellationToken);
        }
        finally
        {
            _lifecycleGate.Release();
        }
    }

    private async Task RefreshDevicesSnapshotLockedAsync(CancellationToken cancellationToken)
    {
        var storeState = await _deviceStore.GetOrInitializeAsync(cancellationToken);
        _pairedDevicesSnapshot = storeState.Devices
            .OrderByDescending(d => d.LastSeenAtUtc ?? d.PairedAtUtc)
            .ToList();
        DevicesChanged?.Invoke(this, EventArgs.Empty);
    }

    private async Task StopWorkerLockedAsync()
    {
        _activeRelayWsUrl = null;
        var cts = Interlocked.Exchange(ref _workerCts, null);
        if (cts is not null)
        {
            try
            {
                cts.Cancel();
            }
            catch
            {
            }
        }

        var ws = Interlocked.Exchange(ref _activeSocket, null);
        if (ws is not null)
        {
            try
            {
                ws.Abort();
            }
            catch
            {
            }
        }

        var task = Interlocked.Exchange(ref _workerTask, null);
        if (task is not null)
        {
            try
            {
                await task.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
            }
            catch
            {
            }
        }

        cts?.Dispose();
    }

    private void SetState(RemoteConnectionState nextState, string? error)
    {
        State = nextState;
        LastError = error;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnSettingsChanged(object? sender, AppSettings settings)
    {
        _ = StartOrRefreshAsync();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _settingsService.SettingsChanged -= OnSettingsChanged;
        var lockTaken = false;
        try
        {
            lockTaken = _lifecycleGate.Wait(1000);
            Task.Run(StopWorkerLockedAsync).GetAwaiter().GetResult();
        }
        catch
        {
        }
        finally
        {
            if (lockTaken)
            {
                _lifecycleGate.Release();
            }
        }

        _lifecycleGate.Dispose();
        _sendLock.Dispose();
    }
}
