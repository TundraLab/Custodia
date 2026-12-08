using System.IO.Enumeration;

namespace TundraDrive.Core.Sync;

public static class SyncIgnoreMatcher
{
    public static bool IsIgnored(string relativePath, IReadOnlyList<string> patterns)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            return false;
        }

        var normalized = relativePath.Replace('\\', '/').TrimStart('/');
        var fileName = Path.GetFileName(normalized);

        if (fileName.Contains(".custodiatmp.", StringComparison.OrdinalIgnoreCase) ||
            fileName.Contains(".tundratmp.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);

        foreach (var rawPattern in patterns)
        {
            if (string.IsNullOrWhiteSpace(rawPattern))
            {
                continue;
            }

            var pattern = rawPattern.Trim().Replace('\\', '/').TrimStart('/');
            if (pattern.EndsWith("/*", StringComparison.Ordinal))
            {
                pattern = pattern[..^2];
            }
            else if (pattern.EndsWith("/", StringComparison.Ordinal))
            {
                pattern = pattern[..^1];
            }

            if (string.IsNullOrWhiteSpace(pattern))
            {
                continue;
            }

            if (!pattern.Contains('/'))
            {
                // Single-segment pattern matches file names, folder names, or any ancestor segment.
                if (segments.Any(s => FileSystemName.MatchesSimpleExpression(pattern, s, ignoreCase: true)))
                {
                    return true;
                }
            }
            else
            {
                if (FileSystemName.MatchesSimpleExpression(pattern, normalized, ignoreCase: true) ||
                    normalized.StartsWith(pattern + "/", StringComparison.OrdinalIgnoreCase) ||
                    normalized.Contains("/" + pattern + "/", StringComparison.OrdinalIgnoreCase) ||
                    normalized.EndsWith("/" + pattern, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
