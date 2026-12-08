using System.Security.Cryptography;
using System.Text;
using Google.Apis.Json;
using Google.Apis.Util.Store;

namespace TundraDrive.Core.Security;

public sealed class SecureFileDataStore : IDataStore
{
    private const string EncryptedPrefix = "CUSTODIA_ENC_V1:";
    private const int NonceSizeBytes = 12;
    private const int TagSizeBytes = 16;

    private readonly string _directoryPath;
    private readonly FileDataStore _innerStore;
    private readonly Func<byte[]?> _masterKeyProvider;

    public SecureFileDataStore(string directoryPath, Func<byte[]?>? masterKeyProvider = null)
    {
        _directoryPath = directoryPath;
        _masterKeyProvider = masterKeyProvider ?? LinuxKeyringMasterKeyProvider.TryGetOrCreateMasterKey;
        PosixPermissionHelper.EnsurePrivateDirectory(_directoryPath);
        _innerStore = new FileDataStore(_directoryPath, fullPath: true);
        PosixPermissionHelper.EnforcePrivateDirectoryFiles0600(_directoryPath);
    }

    public bool IsKeyringEncryptionAvailable => _masterKeyProvider() is { Length: 32 };

    public async Task StoreAsync<T>(string key, T value)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key MUST have a value", nameof(key));
        }

        PosixPermissionHelper.EnsurePrivateDirectory(_directoryPath);
        var masterKey = _masterKeyProvider();
        if (masterKey is { Length: 32 })
        {
            var json = NewtonsoftJsonSerializer.Instance.Serialize(value);
            var encrypted = EncryptPayload(json, masterKey);
            var filePath = GetTokenFilePath<T>(key);
            await File.WriteAllTextAsync(filePath, encrypted, Encoding.UTF8);
            PosixPermissionHelper.EnforcePrivateDirectoryFiles0600(_directoryPath);
            return;
        }

        await _innerStore.StoreAsync(key, value);
        PosixPermissionHelper.EnforcePrivateDirectoryFiles0600(_directoryPath);
    }

    public async Task DeleteAsync<T>(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key MUST have a value", nameof(key));
        }

        await _innerStore.DeleteAsync<T>(key);
        PosixPermissionHelper.EnforcePrivateDirectoryFiles0600(_directoryPath);
    }

    public async Task<T> GetAsync<T>(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            throw new ArgumentException("Key MUST have a value", nameof(key));
        }

        var filePath = GetTokenFilePath<T>(key);
        if (!File.Exists(filePath))
        {
            return default!;
        }

        var raw = (await File.ReadAllTextAsync(filePath, Encoding.UTF8)).Trim();
        if (string.IsNullOrEmpty(raw))
        {
            return default!;
        }

        var masterKey = _masterKeyProvider();
        if (raw.StartsWith(EncryptedPrefix, StringComparison.Ordinal))
        {
            if (masterKey is not { Length: 32 })
            {
                return default!;
            }

            if (!TryDecryptPayload(raw, masterKey, out var decryptedJson))
            {
                return default!;
            }

            return NewtonsoftJsonSerializer.Instance.Deserialize<T>(decryptedJson);
        }

        // Legacy plaintext FileDataStore token: read seamlessly and migrate to encrypted storage when keyring is active.
        var parsed = NewtonsoftJsonSerializer.Instance.Deserialize<T>(raw);
        if (masterKey is { Length: 32 } && parsed is not null)
        {
            try
            {
                var encrypted = EncryptPayload(raw, masterKey);
                await File.WriteAllTextAsync(filePath, encrypted, Encoding.UTF8);
                PosixPermissionHelper.EnforcePrivateDirectoryFiles0600(_directoryPath);
            }
            catch
            {
                // Keep session alive even if lazy migration cannot rewrite right now.
            }
        }

        return parsed;
    }

    public async Task ClearAsync()
    {
        await _innerStore.ClearAsync();
        PosixPermissionHelper.EnforcePrivateDirectoryFiles0600(_directoryPath);
    }

    private string GetTokenFilePath<T>(string key) =>
        Path.Combine(_directoryPath, FileDataStore.GenerateStoredKey(key, typeof(T)));

    private static string EncryptPayload(string plaintext, byte[] key)
    {
        var plaintextBytes = Encoding.UTF8.GetBytes(plaintext);
        var nonce = RandomNumberGenerator.GetBytes(NonceSizeBytes);
        var cipherBytes = new byte[plaintextBytes.Length];
        var tag = new byte[TagSizeBytes];

        using var aes = new AesGcm(key, TagSizeBytes);
        aes.Encrypt(nonce, plaintextBytes, cipherBytes, tag);

        return $"{EncryptedPrefix}{Convert.ToBase64String(nonce)}:{Convert.ToBase64String(tag)}:{Convert.ToBase64String(cipherBytes)}";
    }

    private static bool TryDecryptPayload(string envelope, byte[] key, out string plaintext)
    {
        plaintext = string.Empty;
        try
        {
            var body = envelope[EncryptedPrefix.Length..];
            var parts = body.Split(':');
            if (parts.Length != 3)
            {
                return false;
            }

            var nonce = Convert.FromBase64String(parts[0]);
            var tag = Convert.FromBase64String(parts[1]);
            var cipherBytes = Convert.FromBase64String(parts[2]);
            var plainBytes = new byte[cipherBytes.Length];

            using var aes = new AesGcm(key, TagSizeBytes);
            aes.Decrypt(nonce, cipherBytes, tag, plainBytes);
            plaintext = Encoding.UTF8.GetString(plainBytes);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
