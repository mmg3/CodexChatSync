using System.Text.Json;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Codex;

public sealed record ChatPreviewMessage(string Role, string Text, DateTimeOffset? TimestampUtc);

/// <summary>
/// Reads a lightweight message preview from a thread's rollout JSONL files without loading entire transcripts.
/// </summary>
public static class ThreadPreviewReader
{
    public static IReadOnlyList<ChatPreviewMessage> ReadPreview(CodexThread thread, int maxMessages = 12)
    {
        var messages = new List<ChatPreviewMessage>();
        foreach (var seg in thread.Segments.OrderBy(s => s.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(seg.FullPath))
                continue;

            try
            {
                using var fs = new FileStream(seg.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(fs);
                while (reader.ReadLine() is { } line)
                {
                    if (string.IsNullOrWhiteSpace(line) ||
                        (!line.Contains("\"user\"", StringComparison.Ordinal) &&
                         !line.Contains("\"assistant\"", StringComparison.Ordinal)))
                    {
                        continue;
                    }

                    var msg = TryParseMessage(line);
                    if (msg is null) continue;
                    messages.Add(msg);
                    if (messages.Count >= maxMessages)
                        return messages;
                }
            }
            catch
            {
                // Best-effort preview
            }
        }
        return messages;
    }

    private static ChatPreviewMessage? TryParseMessage(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object)
                return null;

            if (!payload.TryGetProperty("role", out var roleProp) || roleProp.ValueKind != JsonValueKind.String)
                return null;

            var role = roleProp.GetString() ?? string.Empty;
            if (role is not ("user" or "assistant"))
                return null;

            string? text = null;
            if (payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var part in content.EnumerateArray())
                {
                    if (part.ValueKind == JsonValueKind.Object &&
                        part.TryGetProperty("text", out var t) &&
                        t.ValueKind == JsonValueKind.String)
                    {
                        var val = t.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val) && !val.StartsWith("<", StringComparison.Ordinal))
                        {
                            text = val;
                            break;
                        }
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(text))
                return null;

            DateTimeOffset? ts = null;
            if (root.TryGetProperty("timestamp", out var tsProp) &&
                tsProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(tsProp.GetString(), out var dto))
            {
                ts = dto;
            }

            var truncated = text.Length <= 420 ? text : text[..419] + "…";
            return new ChatPreviewMessage(role, truncated, ts);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
