using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace TundraDrive.Core.Remote;

public static class RemoteCrypto
{
    public const int EnvelopeVersion = 1;
    public const string DefaultRelayUrl = "https://relay.tundralab.com.br";
    public const string ExclusiveQrPrefix = "CSQR2.";
    public static readonly TimeSpan DefaultMaxClockSkew = TimeSpan.FromMinutes(5);
    private static readonly byte[] ExclusiveQrSecretKey = Encoding.UTF8.GetBytes("custodia-exclusive-qr-v2-reader");

    public static string ResolveRelayUrl(string? configuredUrl) =>
        string.IsNullOrWhiteSpace(configuredUrl) ? DefaultRelayUrl : configuredUrl.Trim();

    public static string GenerateRandomTokenUrlSafe(int byteCount = 24)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Base64UrlEncode(bytes);
    }

    public static string GenerateRandomHex(int byteCount = 16)
    {
        var bytes = RandomNumberGenerator.GetBytes(byteCount);
        return Convert.ToHexStringLower(bytes);
    }

    public static string Base64UrlEncode(ReadOnlySpan<byte> data)
    {
        return Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
    }

    public static byte[] Base64UrlDecode(string encoded)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(encoded);
        var normalized = encoded.Trim()
            .Replace('-', '+')
            .Replace('_', '/');
        var mod = normalized.Length % 4;
        if (mod == 2)
        {
            normalized += "==";
        }
        else if (mod == 3)
        {
            normalized += "=";
        }
        else if (mod == 1)
        {
            throw new FormatException("Invalid base64url length.");
        }

        return Convert.FromBase64String(normalized);
    }

    public static string Sha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexStringLower(hash);
    }

    public static string GenerateVerificationPin6()
    {
        return RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
    }

    public static string GenerateVerificationPin8()
    {
        return RandomNumberGenerator.GetInt32(0, 100_000_000).ToString("D8");
    }

    public static byte[] DerivePairingScanKey(ReadOnlySpan<byte> rootSecret, string pairCode)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairCode);
        var info = Encoding.UTF8.GetBytes($"custodia-scan-v1:{pairCode.Trim()}");
        return HMACSHA256.HashData(rootSecret, info);
    }

    public static string NormalizeVerificationPin(string? pin)
    {
        if (string.IsNullOrWhiteSpace(pin))
        {
            return string.Empty;
        }

        return new string(pin.Where(char.IsAsciiDigit).ToArray());
    }

    public static byte[] DerivePairingEnvelopeKey(ReadOnlySpan<byte> rootSecret, string pairCode, string verificationPin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairCode);
        var normalizedPin = NormalizeVerificationPin(verificationPin);
        var info = Encoding.UTF8.GetBytes($"custodia-2fa-v1:{pairCode.Trim()}:{normalizedPin}");
        return HMACSHA256.HashData(rootSecret, info);
    }

    public static byte[] DeriveDeviceKey(ReadOnlySpan<byte> rootSecret, string deviceId, string verificationPin)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(deviceId);
        var normalizedPin = NormalizeVerificationPin(verificationPin);
        var info = Encoding.UTF8.GetBytes($"custodia-remote-device-v2:{deviceId.Trim()}:{normalizedPin}");
        return HMACSHA256.HashData(rootSecret, info);
    }

    public static string ComputeHostRelayAuthSignature(ReadOnlySpan<byte> hostAuthSecret, string hostId, long unixSeconds)
    {
        var payload = Encoding.UTF8.GetBytes($"{hostId}:{unixSeconds}");
        var mac = HMACSHA256.HashData(hostAuthSecret, payload);
        return Convert.ToHexStringLower(mac);
    }

    public static RemoteEncryptedEnvelope Encrypt(
        ReadOnlySpan<byte> key32,
        string hostId,
        string deviceId,
        string messageId,
        string plaintextJson,
        DateTimeOffset? sentAtUtc = null)
    {
        if (key32.Length != 32)
        {
            throw new ArgumentException("AES-256-GCM requires a 32-byte key.", nameof(key32));
        }

        var timestamp = sentAtUtc ?? DateTimeOffset.UtcNow;
        var nonce = RandomNumberGenerator.GetBytes(12);
        var plaintext = Encoding.UTF8.GetBytes(plaintextJson);
        var ciphertext = new byte[plaintext.Length];
        var tag = new byte[16];
        var aad = BuildAad(hostId, deviceId, messageId);

        using var aes = new AesGcm(key32, tagSizeInBytes: 16);
        aes.Encrypt(nonce, plaintext, ciphertext, tag, aad);

        return new RemoteEncryptedEnvelope(
            EnvelopeVersion,
            hostId,
            deviceId,
            messageId,
            Base64UrlEncode(nonce),
            Base64UrlEncode(ciphertext),
            Base64UrlEncode(tag),
            timestamp);
    }

    public static string Decrypt(
        ReadOnlySpan<byte> key32,
        RemoteEncryptedEnvelope envelope,
        TimeSpan? maxClockSkew = null,
        DateTimeOffset? referenceUtc = null)
    {
        if (key32.Length != 32)
        {
            throw new ArgumentException("AES-256-GCM requires a 32-byte key.", nameof(key32));
        }

        ArgumentNullException.ThrowIfNull(envelope);
        if (envelope.V != EnvelopeVersion)
        {
            throw new CryptographicException($"Unsupported envelope version: {envelope.V}.");
        }

        var skew = maxClockSkew ?? DefaultMaxClockSkew;
        var now = referenceUtc ?? DateTimeOffset.UtcNow;
        if ((now - envelope.SentAtUtc).Duration() > skew)
        {
            throw new CryptographicException("Remote envelope timestamp outside allowed window.");
        }

        var nonce = Base64UrlDecode(envelope.NonceB64);
        var ciphertext = Base64UrlDecode(envelope.CiphertextB64);
        var tag = Base64UrlDecode(envelope.TagB64);

        if (nonce.Length != 12 || tag.Length != 16)
        {
            throw new CryptographicException("Invalid nonce or authentication tag size.");
        }

        var plaintext = new byte[ciphertext.Length];
        var aad = BuildAad(envelope.HostId, envelope.DeviceId, envelope.MessageId);

        using var aes = new AesGcm(key32, tagSizeInBytes: 16);
        aes.Decrypt(nonce, ciphertext, tag, plaintext, aad);
        return Encoding.UTF8.GetString(plaintext);
    }

    public static string BuildPairingQrUri(
        string hostId,
        string hostName,
        string normalizedHttpRelayUrl,
        string pairCode,
        string rootSecretBase64)
    {
        return $"custodia://pair?v={EnvelopeVersion}" +
               $"&h={Uri.EscapeDataString(hostId)}" +
               $"&n={Uri.EscapeDataString(hostName)}" +
               $"&r={Uri.EscapeDataString(normalizedHttpRelayUrl)}" +
               $"&c={Uri.EscapeDataString(pairCode)}" +
               $"&k={Uri.EscapeDataString(rootSecretBase64)}";
    }

    public static bool TryNormalizeRelayUrls(
        string? rawUrl,
        out Uri? httpBaseUri,
        out Uri? webSocketUri,
        out string? error)
    {
        httpBaseUri = null;
        webSocketUri = null;
        error = null;

        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            error = "Relay URL is empty.";
            return false;
        }

        var trimmed = rawUrl.Trim();
        if (!trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = $"https://{trimmed}";
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed) ||
            string.IsNullOrWhiteSpace(parsed.Host))
        {
            error = "Invalid relay URL.";
            return false;
        }

        var scheme = parsed.Scheme.ToLowerInvariant();
        var isTls = scheme is "https" or "wss";
        var isPlain = scheme is "http" or "ws";
        if (!isTls && !isPlain)
        {
            error = "Unsupported URL scheme. Use https:// or wss://.";
            return false;
        }

        if (isPlain && !IsLoopbackOrPrivateHost(parsed.Host))
        {
            error = "HTTPS/WSS is required for public relay servers.";
            return false;
        }

        var cleanPath = parsed.AbsolutePath.TrimEnd('/');
        var httpScheme = isTls ? "https" : "http";
        var wsScheme = isTls ? "wss" : "ws";

        var httpBuilder = new UriBuilder(parsed)
        {
            Scheme = httpScheme,
            Path = cleanPath,
            Query = string.Empty,
            Fragment = string.Empty
        };

        var wsBuilder = new UriBuilder(parsed)
        {
            Scheme = wsScheme,
            Path = cleanPath,
            Query = string.Empty,
            Fragment = string.Empty
        };

        if (parsed.IsDefaultPort)
        {
            httpBuilder.Port = -1;
            wsBuilder.Port = -1;
        }

        httpBaseUri = httpBuilder.Uri;
        webSocketUri = wsBuilder.Uri;
        return true;
    }

    private static bool IsLoopbackOrPrivateHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (!IPAddress.TryParse(host, out var ip))
        {
            return false;
        }

        if (IPAddress.IsLoopback(ip))
        {
            return true;
        }

        if (ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var b = ip.GetAddressBytes();
        if (b[0] == 10)
        {
            return true;
        }

        if (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
        {
            return true;
        }

        if (b[0] == 192 && b[1] == 168)
        {
            return true;
        }

        // Tailscale / CGNAT private range 100.64.0.0/10.
        return b[0] == 100 && b[1] >= 64 && b[1] <= 127;
    }

    private static byte[] BuildAad(string hostId, string deviceId, string messageId) =>
        Encoding.UTF8.GetBytes($"custodia-v{EnvelopeVersion}|{hostId}|{deviceId}|{messageId}");

    public static string EncodeExclusiveQrToken(string pairingUri)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(pairingUri);

        var utf8 = Encoding.UTF8.GetBytes(pairingUri.Trim());
        var salt = RandomNumberGenerator.GetBytes(4);
        var masked = ApplyExclusiveQrMask(utf8, salt);

        var authInput = new byte[salt.Length + utf8.Length];
        Buffer.BlockCopy(salt, 0, authInput, 0, salt.Length);
        Buffer.BlockCopy(utf8, 0, authInput, salt.Length, utf8.Length);
        var fullTag = HMACSHA256.HashData(ExclusiveQrSecretKey, authInput);

        var packet = new byte[salt.Length + masked.Length + 4];
        Buffer.BlockCopy(salt, 0, packet, 0, salt.Length);
        Buffer.BlockCopy(masked, 0, packet, salt.Length, masked.Length);
        Buffer.BlockCopy(fullTag, 0, packet, salt.Length + masked.Length, 4);

        return ExclusiveQrPrefix + Base64UrlEncode(packet);
    }

    public static bool TryDecodeExclusiveQrToken(string? rawToken, out string pairingUri)
    {
        pairingUri = string.Empty;
        if (string.IsNullOrWhiteSpace(rawToken))
        {
            return false;
        }

        var trimmed = rawToken.Trim();
        if (!trimmed.StartsWith(ExclusiveQrPrefix, StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            var packet = Base64UrlDecode(trimmed[ExclusiveQrPrefix.Length..]);
            if (packet.Length <= 8)
            {
                return false;
            }

            var salt = packet.AsSpan(0, 4).ToArray();
            var maskedLen = packet.Length - 8;
            var masked = packet.AsSpan(4, maskedLen);
            var tag4 = packet.AsSpan(4 + maskedLen, 4);

            var plainBytes = ApplyExclusiveQrMask(masked, salt);
            var authInput = new byte[salt.Length + plainBytes.Length];
            Buffer.BlockCopy(salt, 0, authInput, 0, salt.Length);
            Buffer.BlockCopy(plainBytes, 0, authInput, salt.Length, plainBytes.Length);

            var expectedFullTag = HMACSHA256.HashData(ExclusiveQrSecretKey, authInput);
            if (!CryptographicOperations.FixedTimeEquals(expectedFullTag.AsSpan(0, 4), tag4))
            {
                return false;
            }

            pairingUri = Encoding.UTF8.GetString(plainBytes);
            return pairingUri.StartsWith("custodia://pair", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static byte[] ApplyExclusiveQrMask(ReadOnlySpan<byte> input, byte[] salt4)
    {
        var output = new byte[input.Length];
        var blockInput = new byte[ExclusiveQrSecretKey.Length + salt4.Length + 1];
        Buffer.BlockCopy(ExclusiveQrSecretKey, 0, blockInput, 0, ExclusiveQrSecretKey.Length);
        Buffer.BlockCopy(salt4, 0, blockInput, ExclusiveQrSecretKey.Length, salt4.Length);

        var offset = 0;
        byte counter = 0;
        while (offset < input.Length)
        {
            blockInput[^1] = counter++;
            var keystream = SHA256.HashData(blockInput);
            var chunk = Math.Min(keystream.Length, input.Length - offset);
            for (var i = 0; i < chunk; i++)
            {
                output[offset + i] = (byte)(input[offset + i] ^ keystream[i]);
            }
            offset += chunk;
        }

        return output;
    }
}
