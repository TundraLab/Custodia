using System.Collections.Concurrent;
using System.Diagnostics;

namespace TundraDrive.Desktop.Services;

public sealed record VideoPlayerOption(
    string Id,
    string DisplayName,
    string? ExecutablePath = null,
    bool IsAvailable = true)
{
    public override string ToString() => DisplayName;
}

public sealed record VideoPlayerLaunchSpec(
    string Executable,
    IReadOnlyList<string> Arguments);

public static class VideoPlayerLauncher
{
    public const string AutoPlayerId = "auto";
    public const string SystemPlayerId = "system";
    public const string CustomPlayerId = "custom";

    private sealed record PlayerDefinition(
        string Id,
        string DisplayName,
        string Binary,
        string[] ExtraArgs);

    private static readonly PlayerDefinition[] KnownLinuxPlayers =
    [
        new("mpv", "MPV Media Player", "mpv", ["--force-window=yes"]),
        new("vlc", "VLC Media Player", "vlc", []),
        new("celluloid", "Celluloid", "celluloid", []),
        new("haruna", "Haruna", "haruna", []),
        new("smplayer", "SMPlayer", "smplayer", []),
        new("totem", "GNOME Videos (Totem)", "totem", []),
        new("dragon", "Dragon Player", "dragon", []),
        new("parole", "Parole", "parole", []),
        new("showtime", "GNOME Showtime", "showtime", []),
        new("ffplay", "FFplay (FFmpeg)", "ffplay", ["-autoexit", "-window_title", "Custodia Player"])
    ];

    // Prefer standalone players before xdg-open so hung D-Bus players like Showtime do not freeze AVI/MJPEG playback.
    private static readonly string[] AutoPreferredPlayerIds =
    [
        "mpv",
        "vlc",
        "celluloid",
        "haruna",
        "smplayer",
        "totem",
        "dragon",
        "parole"
    ];

    private static readonly string[] ExtraLinuxBinDirs =
    [
        "/usr/bin",
        "/usr/local/bin",
        "/bin",
        "/snap/bin"
    ];

    private static readonly ConcurrentDictionary<string, long> RecentLaunches = new(StringComparer.Ordinal);
    private static readonly long DebounceWindowTicks = TimeSpan.FromMilliseconds(1500).Ticks;

    public static string? FindExecutable(string binaryName)
    {
        if (string.IsNullOrWhiteSpace(binaryName))
        {
            return null;
        }

        var trimmed = binaryName.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return File.Exists(trimmed) ? trimmed : null;
        }

        var pathEnv = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var searchDirs = pathEnv
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Concat(ExtraLinuxBinDirs)
            .Distinct(StringComparer.Ordinal);

        foreach (var dir in searchDirs)
        {
            try
            {
                var candidate = Path.Combine(dir, trimmed);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
            catch
            {
            }
        }

        return null;
    }

    public static IReadOnlyList<VideoPlayerOption> DetectAvailablePlayers(
        string autoLabel,
        string systemLabel,
        string customLabel,
        Func<string, string?>? findExecutable = null)
    {
        var find = findExecutable ?? FindExecutable;
        var result = new List<VideoPlayerOption>
        {
            new(AutoPlayerId, autoLabel, IsAvailable: true),
            new(SystemPlayerId, systemLabel, OperatingSystem.IsLinux() ? find("xdg-open") : null, IsAvailable: true)
        };

        foreach (var player in KnownLinuxPlayers)
        {
            var resolved = find(player.Binary);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                result.Add(new VideoPlayerOption(player.Id, player.DisplayName, resolved, IsAvailable: true));
            }
        }

        result.Add(new VideoPlayerOption(CustomPlayerId, customLabel, IsAvailable: true));
        return result;
    }

    public static VideoPlayerLaunchSpec? BuildLaunchSpec(
        string localFilePath,
        string? preferredPlayerId,
        string? customCommand,
        Func<string, string?>? findExecutable = null)
    {
        if (string.IsNullOrWhiteSpace(localFilePath))
        {
            return null;
        }

        var find = findExecutable ?? FindExecutable;
        var normalizedId = NormalizePlayerId(preferredPlayerId);

        if (string.Equals(normalizedId, CustomPlayerId, StringComparison.Ordinal))
        {
            return BuildCustomSpec(localFilePath, customCommand, find);
        }

        if (string.Equals(normalizedId, SystemPlayerId, StringComparison.Ordinal))
        {
            var xdgOpen = find("xdg-open");
            return string.IsNullOrWhiteSpace(xdgOpen)
                ? null
                : new VideoPlayerLaunchSpec(xdgOpen, [localFilePath]);
        }

        if (!string.Equals(normalizedId, AutoPlayerId, StringComparison.Ordinal))
        {
            var explicitPlayer = Array.Find(
                KnownLinuxPlayers,
                player => string.Equals(player.Id, normalizedId, StringComparison.Ordinal));
            if (explicitPlayer is not null)
            {
                var resolved = find(explicitPlayer.Binary);
                return string.IsNullOrWhiteSpace(resolved)
                    ? null
                    : new VideoPlayerLaunchSpec(resolved, [.. explicitPlayer.ExtraArgs, localFilePath]);
            }
        }

        foreach (var candidateId in AutoPreferredPlayerIds)
        {
            var player = Array.Find(
                KnownLinuxPlayers,
                p => string.Equals(p.Id, candidateId, StringComparison.Ordinal));
            if (player is null)
            {
                continue;
            }

            var resolved = find(player.Binary);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return new VideoPlayerLaunchSpec(resolved, [.. player.ExtraArgs, localFilePath]);
            }
        }

        var fallbackXdgOpen = find("xdg-open");
        if (!string.IsNullOrWhiteSpace(fallbackXdgOpen))
        {
            return new VideoPlayerLaunchSpec(fallbackXdgOpen, [localFilePath]);
        }

        foreach (var tailId in new[] { "ffplay", "showtime" })
        {
            var tailPlayer = Array.Find(
                KnownLinuxPlayers,
                p => string.Equals(p.Id, tailId, StringComparison.Ordinal));
            if (tailPlayer is null)
            {
                continue;
            }

            var resolved = find(tailPlayer.Binary);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return new VideoPlayerLaunchSpec(resolved, [.. tailPlayer.ExtraArgs, localFilePath]);
            }
        }

        return null;
    }

    public static bool TryLaunchVideo(
        string localFilePath,
        string? preferredPlayerId,
        string? customCommand,
        out string? errorMessage,
        Func<string, string?>? findExecutable = null)
    {
        errorMessage = null;
        if (string.IsNullOrWhiteSpace(localFilePath) || !File.Exists(localFilePath))
        {
            errorMessage = "Video file not found.";
            return false;
        }

        var normalizedId = NormalizePlayerId(preferredPlayerId);

        if (!OperatingSystem.IsLinux())
        {
            if (!TryClaimLaunchSlot($"video:{normalizedId}:{localFilePath}"))
            {
                return true;
            }

            try
            {
                using var process = Process.Start(new ProcessStartInfo(localFilePath)
                {
                    UseShellExecute = true
                });
                return process is not null;
            }
            catch (Exception ex)
            {
                errorMessage = ex.Message;
                return false;
            }
        }

        var find = findExecutable ?? FindExecutable;
        var spec = BuildLaunchSpec(localFilePath, normalizedId, customCommand, find);
        if (spec is null)
        {
            errorMessage = string.Equals(normalizedId, CustomPlayerId, StringComparison.Ordinal)
                ? "Custom player command could not be found."
                : $"Video player '{normalizedId}' is not available on this system.";
            return false;
        }

        if (!TryClaimLaunchSlot($"video:{normalizedId}:{localFilePath}"))
        {
            return true;
        }

        return LaunchDetached(spec, find, out errorMessage);
    }

    public static bool TryLaunchSystemDefault(string localPath, Func<string, string?>? findExecutable = null)
    {
        if (string.IsNullOrWhiteSpace(localPath) || !File.Exists(localPath))
        {
            return false;
        }

        if (!TryClaimLaunchSlot($"system:{localPath}"))
        {
            return true;
        }

        if (!OperatingSystem.IsLinux())
        {
            try
            {
                using var process = Process.Start(new ProcessStartInfo(localPath)
                {
                    UseShellExecute = true
                });
                return process is not null;
            }
            catch
            {
                return false;
            }
        }

        var find = findExecutable ?? FindExecutable;
        var xdgOpen = find("xdg-open") ?? find("gio");
        if (string.IsNullOrWhiteSpace(xdgOpen))
        {
            return false;
        }

        var args = Path.GetFileName(xdgOpen).Equals("gio", StringComparison.OrdinalIgnoreCase)
            ? new[] { "open", localPath }
            : new[] { localPath };
        return LaunchDetached(new VideoPlayerLaunchSpec(xdgOpen, args), find, out _);
    }

    public static IReadOnlyList<string> ParseCommandLine(string? command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            return [];
        }

        var tokens = new List<string>();
        var current = new System.Text.StringBuilder();
        var inSingleQuote = false;
        var inDoubleQuote = false;
        var escaping = false;

        foreach (var ch in command)
        {
            if (escaping)
            {
                current.Append(ch);
                escaping = false;
                continue;
            }

            if (ch == '\\' && !inSingleQuote)
            {
                escaping = true;
                continue;
            }

            if (ch == '\'' && !inDoubleQuote)
            {
                inSingleQuote = !inSingleQuote;
                continue;
            }

            if (ch == '"' && !inSingleQuote)
            {
                inDoubleQuote = !inDoubleQuote;
                continue;
            }

            if (char.IsWhiteSpace(ch) && !inSingleQuote && !inDoubleQuote)
            {
                if (current.Length > 0)
                {
                    tokens.Add(current.ToString());
                    current.Clear();
                }

                continue;
            }

            current.Append(ch);
        }

        if (escaping)
        {
            current.Append('\\');
        }

        if (current.Length > 0)
        {
            tokens.Add(current.ToString());
        }

        return tokens;
    }

    public static string NormalizePlayerId(string? preferredPlayerId)
    {
        return string.IsNullOrWhiteSpace(preferredPlayerId)
            ? AutoPlayerId
            : preferredPlayerId.Trim().ToLowerInvariant();
    }

    private static VideoPlayerLaunchSpec? BuildCustomSpec(
        string localFilePath,
        string? customCommand,
        Func<string, string?> find)
    {
        var tokens = ParseCommandLine(customCommand);
        if (tokens.Count == 0)
        {
            return null;
        }

        var binary = tokens[0];
        var resolved = find(binary);
        if (string.IsNullOrWhiteSpace(resolved))
        {
            if (Path.IsPathRooted(binary) && File.Exists(binary))
            {
                resolved = binary;
            }
            else
            {
                return null;
            }
        }

        var args = new List<string>();
        var replacedPlaceholder = false;
        for (var i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Contains("%f", StringComparison.Ordinal) ||
                token.Contains("%F", StringComparison.Ordinal) ||
                token.Contains("{file}", StringComparison.Ordinal))
            {
                replacedPlaceholder = true;
                token = token
                    .Replace("%f", localFilePath, StringComparison.Ordinal)
                    .Replace("%F", localFilePath, StringComparison.Ordinal)
                    .Replace("{file}", localFilePath, StringComparison.Ordinal);
            }

            args.Add(token);
        }

        if (!replacedPlaceholder)
        {
            args.Add(localFilePath);
        }

        return new VideoPlayerLaunchSpec(resolved, args);
    }

    private static bool LaunchDetached(
        VideoPlayerLaunchSpec spec,
        Func<string, string?> find,
        out string? errorMessage)
    {
        errorMessage = null;
        try
        {
            var setsid = find("setsid");
            if (!string.IsNullOrWhiteSpace(setsid))
            {
                var startInfo = new ProcessStartInfo
                {
                    FileName = setsid,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add("-f");
                startInfo.ArgumentList.Add("--");
                startInfo.ArgumentList.Add(spec.Executable);
                foreach (var arg in spec.Arguments)
                {
                    startInfo.ArgumentList.Add(arg);
                }

                using var proc = Process.Start(startInfo);
                if (proc is null)
                {
                    errorMessage = $"Failed to start '{spec.Executable}'.";
                    return false;
                }

                // Wait briefly for `setsid -f` fork wrapper to exit so no zombie entry remains.
                if (!proc.WaitForExit(1000))
                {
                    return true;
                }

                if (proc.ExitCode != 0)
                {
                    errorMessage = $"Player exited with code {proc.ExitCode}.";
                    return false;
                }

                return true;
            }

            var directInfo = new ProcessStartInfo
            {
                FileName = spec.Executable,
                UseShellExecute = false,
                CreateNoWindow = true
            };
            foreach (var arg in spec.Arguments)
            {
                directInfo.ArgumentList.Add(arg);
            }

            using var directProc = Process.Start(directInfo);
            if (directProc is null)
            {
                errorMessage = $"Failed to start '{spec.Executable}'.";
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            errorMessage = ex.Message;
            return false;
        }
    }

    private static bool TryClaimLaunchSlot(string key)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        if (RecentLaunches.Count > 64)
        {
            foreach (var entry in RecentLaunches)
            {
                if (nowTicks - entry.Value > DebounceWindowTicks)
                {
                    RecentLaunches.TryRemove(entry.Key, out _);
                }
            }
        }

        var claimed = false;
        RecentLaunches.AddOrUpdate(
            key,
            _ =>
            {
                claimed = true;
                return nowTicks;
            },
            (_, previousTicks) =>
            {
                if (nowTicks - previousTicks >= DebounceWindowTicks)
                {
                    claimed = true;
                    return nowTicks;
                }

                claimed = false;
                return previousTicks;
            });

        return claimed;
    }
}
