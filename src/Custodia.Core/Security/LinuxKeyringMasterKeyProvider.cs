using System.Diagnostics;
using System.Security.Cryptography;

namespace TundraDrive.Core.Security;

internal static class LinuxKeyringMasterKeyProvider
{
    private const int KeyLengthBytes = 32;
    private const int CommandTimeoutMs = 2000;
    private static readonly Lock CacheLock = new();
    private static bool _resolved;
    private static byte[]? _cachedKey;

    public static byte[]? TryGetOrCreateMasterKey()
    {
        lock (CacheLock)
        {
            if (_resolved)
            {
                return _cachedKey is null ? null : (byte[])_cachedKey.Clone();
            }

            _cachedKey = ResolveMasterKeyCore();
            _resolved = true;
            return _cachedKey is null ? null : (byte[])_cachedKey.Clone();
        }
    }

    private static byte[]? ResolveMasterKeyCore()
    {
        if (!OperatingSystem.IsLinux())
        {
            return null;
        }

        if (string.Equals(Environment.GetEnvironmentVariable("CUSTODIA_DISABLE_KEYRING"), "1", StringComparison.Ordinal))
        {
            return null;
        }

        // Skip subprocess probing in headless or non-session environments where no Secret Service exists.
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DBUS_SESSION_BUS_ADDRESS")))
        {
            return null;
        }

        var toolPath = ResolveSecretToolPath();
        if (toolPath is null)
        {
            return null;
        }

        var existing = TryLookupKey(toolPath);
        if (existing is { Length: KeyLengthBytes })
        {
            return existing;
        }

        var created = RandomNumberGenerator.GetBytes(KeyLengthBytes);
        return TryStoreKey(toolPath, created) ? created : null;
    }

    private static string? ResolveSecretToolPath()
    {
        string[] candidates = ["/usr/bin/secret-tool", "/bin/secret-tool", "/usr/local/bin/secret-tool"];
        foreach (var path in candidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static byte[]? TryLookupKey(string toolPath)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = toolPath,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("lookup");
            psi.ArgumentList.Add("application");
            psi.ArgumentList.Add("custodia");
            psi.ArgumentList.Add("purpose");
            psi.ArgumentList.Add("oauth-token-key");

            using var process = Process.Start(psi);
            if (process is null)
            {
                return null;
            }

            var output = process.StandardOutput.ReadToEnd().Trim();
            if (!process.WaitForExit(CommandTimeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }

            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(output))
            {
                return null;
            }

            var decoded = Convert.FromBase64String(output);
            return decoded.Length == KeyLengthBytes ? decoded : null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryStoreKey(string toolPath, byte[] key)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = toolPath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("store");
            psi.ArgumentList.Add("--label=Custodia OAuth Token Vault");
            psi.ArgumentList.Add("application");
            psi.ArgumentList.Add("custodia");
            psi.ArgumentList.Add("purpose");
            psi.ArgumentList.Add("oauth-token-key");

            using var process = Process.Start(psi);
            if (process is null)
            {
                return false;
            }

            process.StandardInput.Write(Convert.ToBase64String(key));
            process.StandardInput.Close();

            if (!process.WaitForExit(CommandTimeoutMs))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return false;
            }

            return process.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
