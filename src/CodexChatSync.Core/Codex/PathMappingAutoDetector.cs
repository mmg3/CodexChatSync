using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Codex;

/// <summary>
/// Inspects remote or ZIP thread paths that do not exist locally and suggests
/// automatic prefix mappings to the current user's profile directory.
/// </summary>
public static class PathMappingAutoDetector
{
    public static IReadOnlyList<PathMapping> SuggestMappings(
        IEnumerable<string> remoteCwds,
        IReadOnlyList<PathMapping>? existingMappings = null,
        string? localUserProfile = null)
    {
        var profile = string.IsNullOrWhiteSpace(localUserProfile)
            ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)
            : localUserProfile!;

        var existingKeys = new HashSet<string>(
            (existingMappings ?? [])
                .Select(m => NormalizeKey(m.SourcePrefix)),
            StringComparer.OrdinalIgnoreCase);

        var suggestions = new Dictionary<string, PathMapping>(StringComparer.OrdinalIgnoreCase);

        foreach (var raw in remoteCwds)
        {
            if (string.IsNullOrWhiteSpace(raw))
                continue;

            var clean = PathMapping.StripExtendedPrefix(raw).Trim();
            // Already exists locally (only meaningful when caller passes real local profile)
            if (string.IsNullOrWhiteSpace(localUserProfile) && Directory.Exists(clean))
                continue;

            var detectedPrefix = ExtractUserProfilePrefix(clean);
            if (detectedPrefix is null)
                continue;

            // Skip if it already matches current user's profile
            var detectedNorm = NormalizeKey(detectedPrefix);
            var localNorm = NormalizeKey(profile);
            if (detectedNorm.Equals(localNorm, StringComparison.OrdinalIgnoreCase))
                continue;

            if (existingKeys.Contains(detectedNorm) || suggestions.ContainsKey(detectedNorm))
                continue;

            suggestions[detectedNorm] = new PathMapping
            {
                Enabled = true,
                SourcePrefix = detectedPrefix,
                TargetPrefix = profile
            };
        }

        return suggestions.Values.ToList();
    }

    public static string? ExtractUserProfilePrefix(string path)
    {
        var clean = PathMapping.StripExtendedPrefix(path);

        // Windows: C:\Users\<username>
        var winParts = clean.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (winParts.Length >= 3 &&
            winParts[0].EndsWith(':') &&
            winParts[1].Equals("Users", StringComparison.OrdinalIgnoreCase))
        {
            return $"{winParts[0]}\\{winParts[1]}\\{winParts[2]}";
        }

        // POSIX / Linux: /home/<username>
        if (clean.StartsWith('/'))
        {
            var posixParts = clean.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (posixParts.Length >= 2 && posixParts[0].Equals("home", StringComparison.OrdinalIgnoreCase))
                return $"/{posixParts[0]}/{posixParts[1]}";
            if (posixParts.Length >= 2 && posixParts[0].Equals("Users", StringComparison.OrdinalIgnoreCase))
                return $"/{posixParts[0]}/{posixParts[1]}";
        }

        return null;
    }

    private static string NormalizeKey(string path) =>
        PathMapping.NormalizeForMatch(path).TrimEnd('\\');
}
