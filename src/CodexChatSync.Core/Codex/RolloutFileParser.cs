using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexChatSync.Core.Codex;

public sealed record ParsedRolloutFileName(
    string ThreadId,
    string? SegmentId,
    DateTimeOffset? TimestampUtc);

public sealed record RolloutSessionMeta(
    string? ThreadId,
    string? SessionId,
    DateTimeOffset? TimestampUtc,
    string? Cwd,
    string? Originator,
    string? CliVersion,
    string? Source,
    string? ThreadSource,
    string? ModelProvider,
    string? HistoryMode,
    string? FirstUserMessage);

/// <summary>
/// Parses rollout JSONL filenames and lightweight header metadata without loading full transcripts into memory.
/// </summary>
public static partial class RolloutFileParser
{
    // Matches: rollout-2026-12-16T10-12-52-<threadId>[_<segmentId>].jsonl
    [GeneratedRegex(
        @"^rollout-(?<ts>\d{4}-\d{2}-\d{2}T\d{2}-\d{2}-\d{2})-(?<id>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})(?:_(?<seg>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}))?\.jsonl$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant)]
    private static partial Regex RolloutNameRegex();

    public static ParsedRolloutFileName? ParseFileName(string fileName)
    {
        var match = RolloutNameRegex().Match(fileName);
        if (!match.Success)
            return null;

        var threadId = match.Groups["id"].Value.ToLowerInvariant();
        var segmentId = match.Groups["seg"].Success ? match.Groups["seg"].Value.ToLowerInvariant() : null;

        DateTimeOffset? ts = null;
        if (DateTime.TryParseExact(
                match.Groups["ts"].Value,
                "yyyy-MM-dd'T'HH-mm-ss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var parsed))
        {
            ts = new DateTimeOffset(parsed).ToUniversalTime();
        }

        return new ParsedRolloutFileName(threadId, segmentId, ts);
    }

    public static RolloutSessionMeta ReadSessionMeta(string fullPath, bool scanFirstUserMessage = false)
    {
        string? threadId = null;
        string? sessionId = null;
        DateTimeOffset? timestampUtc = null;
        string? cwd = null;
        string? originator = null;
        string? cliVersion = null;
        string? source = null;
        string? threadSource = null;
        string? modelProvider = null;
        string? historyMode = null;
        string? firstUserMessage = null;

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);

            var lineIndex = 0;
            var maxScanLines = scanFirstUserMessage ? 80 : 1;

            while (lineIndex < maxScanLines && reader.ReadLine() is { } line)
            {
                lineIndex++;
                if (string.IsNullOrWhiteSpace(line))
                    continue;

                if (lineIndex == 1 || line.Contains("\"session_meta\"", StringComparison.Ordinal))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(line);
                        var root = doc.RootElement;
                        if (root.TryGetProperty("type", out var typeProp) &&
                            typeProp.GetString() == "session_meta" &&
                            root.TryGetProperty("payload", out var payload) &&
                            payload.ValueKind == JsonValueKind.Object)
                        {
                            threadId = GetString(payload, "id");
                            sessionId = GetString(payload, "session_id");
                            cwd = GetString(payload, "cwd");
                            originator = GetString(payload, "originator");
                            cliVersion = GetString(payload, "cli_version");
                            source = GetRawStringOrJson(payload, "source");
                            threadSource = GetString(payload, "thread_source");
                            modelProvider = GetString(payload, "model_provider");
                            historyMode = GetString(payload, "history_mode");

                            var tsStr = GetString(payload, "timestamp") ?? GetString(root, "timestamp");
                            if (DateTimeOffset.TryParse(tsStr, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var dto))
                                timestampUtc = dto.ToUniversalTime();

                            if (!scanFirstUserMessage)
                                break;
                        }
                    }
                    catch (JsonException)
                    {
                        // Ignore malformed line
                    }
                }
                else if (scanFirstUserMessage && firstUserMessage is null && line.Contains("\"user\"", StringComparison.Ordinal))
                {
                    firstUserMessage = TryExtractFirstUserMessage(line);
                    if (firstUserMessage is not null)
                        break;
                }
            }
        }
        catch
        {
            // Caller handles missing/partial metadata gracefully
        }

        return new RolloutSessionMeta(
            threadId,
            sessionId,
            timestampUtc,
            cwd,
            originator,
            cliVersion,
            source,
            threadSource,
            modelProvider,
            historyMode,
            firstUserMessage);
    }

    private static string? TryExtractFirstUserMessage(string jsonLine)
    {
        try
        {
            using var doc = JsonDocument.Parse(jsonLine);
            var root = doc.RootElement;
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                return null;

            if (payload.TryGetProperty("role", out var role) && role.GetString() == "user" &&
                payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("text", out var text) &&
                        text.ValueKind == JsonValueKind.String)
                    {
                        var str = text.GetString();
                        if (!string.IsNullOrWhiteSpace(str) && !str.TrimStart().StartsWith("<", StringComparison.Ordinal))
                            return str.Trim();
                    }
                }
            }
        }
        catch (JsonException)
        {
            // Ignore
        }
        return null;
    }

    private static string? GetString(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static string? GetRawStringOrJson(JsonElement obj, string property)
    {
        if (!obj.TryGetProperty(property, out var p))
            return null;
        return p.ValueKind switch
        {
            JsonValueKind.String => p.GetString(),
            JsonValueKind.Null or JsonValueKind.Undefined => null,
            _ => p.GetRawText()
        };
    }
}
