namespace TundraDrive.Core.Integration;

public static class FileManagerEmblems
{
    public const string EmblemSynced = "emblem-custodia-synced";
    public const string EmblemSyncing = "emblem-custodia-syncing";
    public const string EmblemPaused = "emblem-custodia-paused";
    public const string EmblemError = "emblem-custodia-error";

    public static readonly string[] AllEmblems =
    [
        EmblemSynced,
        EmblemSyncing,
        EmblemPaused,
        EmblemError
    ];
}

public sealed record FileManagerPathStatus(
    string State,
    string Emblem,
    bool IsSyncRoot,
    string? FolderId,
    string? FolderName,
    string? RemoteId,
    bool IsFolder,
    bool IsPaused,
    bool CanSyncNow,
    bool CanOpenDrive,
    bool CanCopyLink,
    bool CanTogglePause,
    bool CanAddFolder,
    bool CanUpload,
    bool CanShowInApp,
    string? DriveUrl);

public sealed record FileManagerActionRequest(
    string Action,
    IReadOnlyList<string> Paths);

public sealed record FileManagerActionResult(
    bool Ok,
    string? Message = null,
    string? Url = null,
    string? Error = null);

public sealed record FileManagerEnvironmentStatus(
    bool IsNautilusInstalled,
    bool IsNautilusPythonInstalled,
    bool IsDolphinInstalled,
    bool NautilusExtensionInstalled,
    bool NautilusScriptsInstalled,
    bool DolphinServiceMenuInstalled);

public static class ShellCliArguments
{
    public const string ShellActionFlag = "--shell-action";
    public const string ShellStatusFlag = "--shell-status";

    public static bool TryParseShellAction(string[]? args, out string action, out string[] paths)
    {
        action = string.Empty;
        paths = [];

        if (args is null || args.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            if (string.Equals(arg, ShellActionFlag, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    return false;
                }

                action = args[i + 1].Trim().ToLowerInvariant();
                paths = args
                    .Skip(i + 2)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(NormalizePathArg)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToArray();
                return true;
            }

            if (arg.StartsWith(ShellActionFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                var rawAction = arg[(ShellActionFlag.Length + 1)..].Trim();
                if (string.IsNullOrWhiteSpace(rawAction))
                {
                    return false;
                }

                action = rawAction.ToLowerInvariant();
                paths = args
                    .Skip(i + 1)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .Select(NormalizePathArg)
                    .Where(p => !string.IsNullOrWhiteSpace(p))
                    .ToArray();
                return true;
            }
        }

        return false;
    }

    public static bool TryParseShellStatus(string[]? args, out string path)
    {
        path = string.Empty;

        if (args is null || args.Length == 0)
        {
            return false;
        }

        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            if (string.Equals(arg, ShellStatusFlag, StringComparison.OrdinalIgnoreCase))
            {
                if (i + 1 >= args.Length || string.IsNullOrWhiteSpace(args[i + 1]))
                {
                    return false;
                }

                path = NormalizePathArg(args[i + 1]);
                return !string.IsNullOrWhiteSpace(path);
            }

            if (arg.StartsWith(ShellStatusFlag + "=", StringComparison.OrdinalIgnoreCase))
            {
                var rawPath = arg[(ShellStatusFlag.Length + 1)..];
                path = NormalizePathArg(rawPath);
                return !string.IsNullOrWhiteSpace(path);
            }
        }

        return false;
    }

    public static string NormalizePathArg(string rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return string.Empty;
        }

        var trimmed = rawPath.Trim();
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) &&
            Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) &&
            fileUri.IsFile)
        {
            return fileUri.LocalPath;
        }

        return trimmed;
    }
}
