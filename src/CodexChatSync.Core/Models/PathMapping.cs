using System.Text.Json.Serialization;

namespace CodexChatSync.Core.Models;

/// <summary>
/// Maps a project directory prefix from a source machine to a target machine.
/// </summary>
public sealed class PathMapping
{
    [JsonPropertyName("sourcePrefix")]
    public string SourcePrefix { get; set; } = string.Empty;

    [JsonPropertyName("targetPrefix")]
    public string TargetPrefix { get; set; } = string.Empty;

    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; } = true;

    /// <summary>
    /// Applies the best matching (longest prefix) mapping to a path.
    /// Matching is case-insensitive and treats '/' and '\' equivalently.
    /// </summary>
    public static string ApplyAll(string path, IEnumerable<PathMapping>? mappings)
    {
        if (string.IsNullOrWhiteSpace(path) || mappings is null)
            return path;

        var cleanPath = StripExtendedPrefix(path);
        var normalizedPath = NormalizeForMatch(cleanPath);

        PathMapping? best = null;
        var bestLen = -1;

        foreach (var mapping in mappings)
        {
            if (!mapping.Enabled || string.IsNullOrWhiteSpace(mapping.SourcePrefix) || string.IsNullOrWhiteSpace(mapping.TargetPrefix))
                continue;

            var srcNorm = NormalizeForMatch(StripExtendedPrefix(mapping.SourcePrefix)).TrimEnd('\\');
            if (srcNorm.Length == 0)
                continue;

            var matches = normalizedPath.Equals(srcNorm, StringComparison.OrdinalIgnoreCase) ||
                          normalizedPath.StartsWith(srcNorm + "\\", StringComparison.OrdinalIgnoreCase);

            if (matches && srcNorm.Length > bestLen)
            {
                best = mapping;
                bestLen = srcNorm.Length;
            }
        }

        if (best is null)
            return path;

        var sourceClean = StripExtendedPrefix(best.SourcePrefix).TrimEnd('\\', '/');
        var targetClean = StripExtendedPrefix(best.TargetPrefix).TrimEnd('\\', '/');

        var separator = targetClean.Contains('/') && !targetClean.Contains('\\') ? '/' : '\\';
        var remainder = cleanPath.Length > sourceClean.Length ? cleanPath[sourceClean.Length..] : string.Empty;
        remainder = remainder.Replace('/', separator).Replace('\\', separator);

        var combined = targetClean + remainder;
        var keepExtendedPrefix = path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
                                 !targetClean.StartsWith('/');
        return keepExtendedPrefix ? @"\\?\" + combined : combined;
    }

    public static bool TryParse(string expression, out PathMapping? mapping, out string? error)
    {
        mapping = null;
        error = null;
        var idx = expression.IndexOf('=');
        if (idx <= 0 || idx >= expression.Length - 1)
        {
            error = $"Formato inválido '{expression}'. Usa: origen=destino";
            return false;
        }

        var src = expression[..idx].Trim().Trim('"');
        var dst = expression[(idx + 1)..].Trim().Trim('"');
        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst))
        {
            error = $"Formato inválido '{expression}'. Ni origen ni destino pueden estar vacíos.";
            return false;
        }

        mapping = new PathMapping { SourcePrefix = src, TargetPrefix = dst, Enabled = true };
        return true;
    }

    public static string StripExtendedPrefix(string path) =>
        path.StartsWith(@"\\?\", StringComparison.Ordinal) ? path[4..] : path;

    public static string NormalizeForMatch(string path) =>
        StripExtendedPrefix(path).Replace('/', '\\');
}
