using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace TundraDrive.Core.Integration;

public static class FileManagerIpcClient
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static async Task<(bool Connected, FileManagerActionResult? Result)> TrySendActionAsync(
        string action,
        IReadOnlyList<string> paths,
        string? socketPath = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(action))
        {
            return (false, null);
        }

        var requestJson = JsonSerializer.Serialize(new
        {
            cmd = "action",
            action = action.Trim().ToLowerInvariant(),
            paths = paths ?? []
        }, JsonOptions);

        var responseLine = await TrySendRawLineAsync(
            requestJson,
            socketPath,
            timeout ?? TimeSpan.FromSeconds(30),
            cancellationToken);

        if (responseLine is null)
        {
            return (false, null);
        }

        try
        {
            var result = JsonSerializer.Deserialize<FileManagerActionResult>(responseLine, JsonOptions);
            return (true, result);
        }
        catch (JsonException)
        {
            return (true, new FileManagerActionResult(false, Error: "invalid_response"));
        }
    }

    public static async Task<string?> TryQueryStatusAsync(
        string path,
        string? socketPath = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        var requestJson = JsonSerializer.Serialize(new
        {
            cmd = "status",
            path
        }, JsonOptions);

        return await TrySendRawLineAsync(
            requestJson,
            socketPath,
            timeout ?? TimeSpan.FromMilliseconds(1500),
            cancellationToken);
    }

    public static async Task<string?> TrySendRawLineAsync(
        string jsonLine,
        string? socketPath = null,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var effectiveSocketPath = string.IsNullOrWhiteSpace(socketPath)
            ? FileManagerIpcServer.ResolveDefaultSocketPath()
            : socketPath;

        if (!File.Exists(effectiveSocketPath))
        {
            return null;
        }

        try
        {
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            linkedCts.CancelAfter(timeout ?? TimeSpan.FromMilliseconds(1500));

            using var client = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            await client.ConnectAsync(new UnixDomainSocketEndPoint(effectiveSocketPath), linkedCts.Token);

            using var stream = new NetworkStream(client, ownsSocket: false);
            var payload = Encoding.UTF8.GetBytes(jsonLine.TrimEnd('\r', '\n') + "\n");
            await stream.WriteAsync(payload, linkedCts.Token);
            await stream.FlushAsync(linkedCts.Token);

            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, leaveOpen: true);
            return await reader.ReadLineAsync(linkedCts.Token);
        }
        catch
        {
            return null;
        }
    }
}
