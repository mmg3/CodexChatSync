using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Codex;

/// <summary>
/// Rewrites project directory references (cwd and runtime_workspace_roots) inside
/// rollout JSONL events (session_meta and turn_context) while leaving all other lines byte-identical.
/// </summary>
public static class RolloutPathRemapper
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public static byte[] RemapRolloutBytes(byte[] rawBytes, IReadOnlyList<PathMapping>? mappings, out int linesModified)
    {
        linesModified = 0;
        if (mappings is null || mappings.Count == 0 || !mappings.Any(m => m.Enabled))
            return rawBytes;

        var content = Encoding.UTF8.GetString(rawBytes);
        var hasTrailingNewline = content.EndsWith('\n');
        var usesCrLf = content.Contains("\r\n", StringComparison.Ordinal);
        var newline = usesCrLf ? "\r\n" : "\n";

        var lines = content.Replace("\r\n", "\n").Split('\n');
        var sb = new StringBuilder(content.Length + 256);

        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            if (i == lines.Length - 1 && hasTrailingNewline && line.Length == 0)
                break;

            var rewritten = line;
            if (line.Length > 0 &&
                (line.Contains("\"session_meta\"", StringComparison.Ordinal) ||
                 line.Contains("\"turn_context\"", StringComparison.Ordinal)))
            {
                if (TryRewriteLine(line, mappings, out var candidate))
                {
                    rewritten = candidate;
                    linesModified++;
                }
            }

            if (i > 0)
                sb.Append(newline);
            sb.Append(rewritten);
        }

        if (hasTrailingNewline)
            sb.Append(newline);

        return linesModified == 0 ? rawBytes : Encoding.UTF8.GetBytes(sb.ToString());
    }

    private static bool TryRewriteLine(string line, IReadOnlyList<PathMapping> mappings, out string rewritten)
    {
        rewritten = line;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(line);
        }
        catch (JsonException)
        {
            return false;
        }

        if (node is not JsonObject root)
            return false;

        var type = root["type"]?.GetValue<string>();
        if (type is not ("session_meta" or "turn_context"))
            return false;

        if (root["payload"] is not JsonObject payload)
            return false;

        var changed = false;

        if (payload["cwd"] is JsonValue cwdVal && cwdVal.TryGetValue<string>(out var cwdStr))
        {
            var mapped = PathMapping.ApplyAll(cwdStr, mappings);
            if (!string.Equals(mapped, cwdStr, StringComparison.Ordinal))
            {
                payload["cwd"] = mapped;
                changed = true;
            }
        }

        if (payload["runtime_workspace_roots"] is JsonArray roots)
        {
            for (var i = 0; i < roots.Count; i++)
            {
                if (roots[i] is JsonValue rv && rv.TryGetValue<string>(out var rStr))
                {
                    var mapped = PathMapping.ApplyAll(rStr, mappings);
                    if (!string.Equals(mapped, rStr, StringComparison.Ordinal))
                    {
                        roots[i] = mapped;
                        changed = true;
                    }
                }
            }
        }

        if (!changed)
            return false;

        rewritten = root.ToJsonString(JsonOptions);
        return true;
    }
}
