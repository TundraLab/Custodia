using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Logging;
using TundraDrive.Core.Configuration;
using TundraDrive.Core.Sync;

namespace TundraDrive.Core.Integration;

public sealed class FileManagerIpcServer : IDisposable
{
    private const int MaxLineBytes = 64 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly FileManagerStatusResolver _statusResolver;
    private readonly IDriveSyncService _syncService;
    private readonly IAppSettingsService _settingsService;
    private readonly ILogger<FileManagerIpcServer> _logger;
    private readonly string _socketPath;

    private Func<FileManagerActionRequest, CancellationToken, Task<FileManagerActionResult>>? _actionHandler;
    private Socket? _serverSocket;
    private CancellationTokenSource? _cts;
    private Task? _acceptTask;
    private int _disposed;

    public FileManagerIpcServer(
        FileManagerStatusResolver statusResolver,
        IDriveSyncService syncService,
        IAppSettingsService settingsService,
        ILogger<FileManagerIpcServer> logger,
        string? socketPath = null)
    {
        _statusResolver = statusResolver;
        _syncService = syncService;
        _settingsService = settingsService;
        _logger = logger;
        _socketPath = string.IsNullOrWhiteSpace(socketPath)
            ? ResolveDefaultSocketPath()
            : socketPath;
    }

    public string SocketPath => _socketPath;
    public bool IsRunning => _serverSocket is not null && Volatile.Read(ref _disposed) == 0;

    public static string ResolveDefaultSocketPath()
    {
        var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        if (!string.IsNullOrWhiteSpace(runtimeDir) && Directory.Exists(runtimeDir))
        {
            var candidate = Path.Combine(runtimeDir, "custodia-shell.sock");
            if (Encoding.UTF8.GetByteCount(candidate) < 100)
            {
                return candidate;
            }
        }

        var uid = OperatingSystem.IsLinux() ? GetUidSafe() : (uint)(Environment.UserName.GetHashCode() & 0x7fffffff);
        return Path.Combine(Path.GetTempPath(), $"custodia-shell-{uid}.sock");
    }

    public void Start(Func<FileManagerActionRequest, CancellationToken, Task<FileManagerActionResult>>? actionHandler = null)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        if (_serverSocket is not null)
        {
            if (actionHandler is not null)
            {
                _actionHandler = actionHandler;
            }

            return;
        }

        _actionHandler = actionHandler;

        try
        {
            var dir = Path.GetDirectoryName(_socketPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            if (File.Exists(_socketPath))
            {
                File.Delete(_socketPath);
            }

            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.Bind(new UnixDomainSocketEndPoint(_socketPath));
            socket.Listen(32);

            if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
            {
                try
                {
                    File.SetUnixFileMode(_socketPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                }
                catch
                {
                    // Best-effort socket permissions.
                }
            }

            _serverSocket = socket;
            _cts = new CancellationTokenSource();
            _acceptTask = Task.Run(() => AcceptLoopAsync(_cts.Token));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start file manager IPC socket at {SocketPath}.", _socketPath);
            _serverSocket?.Dispose();
            _serverSocket = null;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        var server = _serverSocket;
        if (server is null)
        {
            return;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var client = await server.AcceptAsync(cancellationToken);
                _ = Task.Run(() => HandleClientAsync(client, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (Exception ex)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    break;
                }

                _logger.LogDebug(ex, "File manager IPC accept error.");
            }
        }
    }

    private async Task HandleClientAsync(Socket client, CancellationToken serverCt)
    {
        using (client)
        {
            try
            {
                using var stream = new NetworkStream(client, ownsSocket: false);
                using var readCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                readCts.CancelAfter(TimeSpan.FromSeconds(2));

                var line = await ReadBoundedLineAsync(stream, MaxLineBytes, readCts.Token);
                if (string.IsNullOrWhiteSpace(line))
                {
                    return;
                }

                var responseJson = await ProcessRequestLineAsync(line, serverCt);
                var payload = Encoding.UTF8.GetBytes(responseJson + "\n");

                using var writeCts = CancellationTokenSource.CreateLinkedTokenSource(serverCt);
                writeCts.CancelAfter(TimeSpan.FromSeconds(5));
                await stream.WriteAsync(payload, writeCts.Token);
                await stream.FlushAsync(writeCts.Token);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "File manager IPC client request failed.");
            }
        }
    }

    private async Task<string> ProcessRequestLineAsync(string line, CancellationToken cancellationToken)
    {
        IpcCommandRequest? req;
        try
        {
            req = JsonSerializer.Deserialize<IpcCommandRequest>(line, JsonOptions);
        }
        catch (JsonException)
        {
            return JsonSerializer.Serialize(new IpcErrorResponse(false, "invalid_json"), JsonOptions);
        }

        if (req is null || string.IsNullOrWhiteSpace(req.Cmd))
        {
            return JsonSerializer.Serialize(new IpcErrorResponse(false, "missing_cmd"), JsonOptions);
        }

        switch (req.Cmd.Trim().ToLowerInvariant())
        {
            case "ping":
            {
                var settings = _settingsService.Current;
                var response = new IpcPingResponse(
                    Ok: true,
                    Version: AppVersionInfo.CurrentVersion,
                    NautilusEnabled: settings.NautilusIntegrationEnabled,
                    DolphinEnabled: settings.DolphinIntegrationEnabled,
                    Language: settings.Language,
                    Connected: _syncService.CurrentAccount.IsConnected,
                    Online: _syncService.IsOnline);
                return JsonSerializer.Serialize(response, JsonOptions);
            }

            case "status":
            {
                if (string.IsNullOrWhiteSpace(req.Path))
                {
                    return JsonSerializer.Serialize(new IpcErrorResponse(false, "missing_path"), JsonOptions);
                }

                var status = await _statusResolver.ResolveStatusAsync(req.Path, cancellationToken);
                return JsonSerializer.Serialize(new IpcStatusResponse(true, status), JsonOptions);
            }

            case "status_batch":
            {
                var paths = req.Paths ?? [];
                var results = await _statusResolver.ResolveStatusBatchAsync(paths, cancellationToken);
                return JsonSerializer.Serialize(new IpcStatusBatchResponse(true, results), JsonOptions);
            }

            case "action":
            {
                if (string.IsNullOrWhiteSpace(req.Action))
                {
                    return JsonSerializer.Serialize(new IpcErrorResponse(false, "missing_action"), JsonOptions);
                }

                var handler = _actionHandler;
                if (handler is null)
                {
                    return JsonSerializer.Serialize(new IpcErrorResponse(false, "action_handler_unavailable"), JsonOptions);
                }

                var actionReq = new FileManagerActionRequest(
                    req.Action.Trim().ToLowerInvariant(),
                    req.Paths ?? []);
                var result = await handler(actionReq, cancellationToken);
                return JsonSerializer.Serialize(result, JsonOptions);
            }

            default:
                return JsonSerializer.Serialize(new IpcErrorResponse(false, "unknown_cmd"), JsonOptions);
        }
    }

    private static async Task<string?> ReadBoundedLineAsync(
        NetworkStream stream,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        var buffer = new byte[1024];
        using var ms = new MemoryStream();

        while (ms.Length < maxBytes)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read <= 0)
            {
                break;
            }

            var newlineIndex = Array.IndexOf(buffer, (byte)'\n', 0, read);
            if (newlineIndex >= 0)
            {
                ms.Write(buffer, 0, newlineIndex);
                break;
            }

            var allowed = Math.Min(read, maxBytes - (int)ms.Length);
            ms.Write(buffer, 0, allowed);
        }

        if (ms.Length == 0)
        {
            return null;
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length).Trim();
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _cts?.Cancel();
        }
        catch
        {
        }

        try
        {
            _serverSocket?.Dispose();
        }
        catch
        {
        }

        try
        {
            _acceptTask?.Wait(500);
        }
        catch
        {
        }

        try
        {
            if (File.Exists(_socketPath))
            {
                File.Delete(_socketPath);
            }
        }
        catch
        {
        }

        _cts?.Dispose();
        _serverSocket = null;
        _cts = null;
    }

    private static uint GetUidSafe()
    {
        try
        {
            return geteuid();
        }
        catch
        {
            return 1000;
        }
    }

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint geteuid();

    private sealed class IpcCommandRequest
    {
        public string? Cmd { get; set; }
        public string? Path { get; set; }
        public string? Action { get; set; }
        public List<string>? Paths { get; set; }
    }

    private sealed record IpcPingResponse(
        bool Ok,
        string Version,
        bool NautilusEnabled,
        bool DolphinEnabled,
        string Language,
        bool Connected,
        bool Online);

    private sealed record IpcStatusResponse(bool Ok, FileManagerPathStatus Status);

    private sealed record IpcStatusBatchResponse(bool Ok, IReadOnlyDictionary<string, FileManagerPathStatus> Results);

    private sealed record IpcErrorResponse(bool Ok, string Error);
}
