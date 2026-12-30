using System.Text;
using System.Text.Json;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Codex;

/// <summary>
/// Exports a single Codex Desktop chat thread to a readable Markdown (.md) document.
/// </summary>
public static class ThreadMarkdownExporter
{
    public static string RenderMarkdown(CodexThread thread)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# {thread.DisplayTitle}");
        sb.AppendLine();
        sb.AppendLine($"- **ID:** `{thread.Id}`");
        sb.AppendLine($"- **Proyecto:** {thread.DisplayProject}");
        if (!string.IsNullOrWhiteSpace(thread.Cwd))
            sb.AppendLine($"- **Ruta (`cwd`):** `{thread.Cwd}`");
        if (!string.IsNullOrWhiteSpace(thread.Model))
            sb.AppendLine($"- **Modelo:** `{thread.Model}`");
        if (!string.IsNullOrWhiteSpace(thread.GitBranch))
            sb.AppendLine($"- **Rama git:** `{thread.GitBranch}`");
        sb.AppendLine($"- **Creado:** {thread.CreatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- **Actualizado:** {thread.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"- **Segmentos:** {thread.Segments.Count}");
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine();

        var count = 0;
        foreach (var seg in thread.Segments.OrderBy(s => s.RelativePath, StringComparer.OrdinalIgnoreCase))
        {
            if (!File.Exists(seg.FullPath))
                continue;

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

                var parsed = TryExtractTurn(line);
                if (parsed is null) continue;

                var (role, text, ts) = parsed.Value;
                var heading = role == "user" ? "Tú" : "Codex";
                var timeTag = ts.HasValue ? $" · *{ts.Value.ToLocalTime():yyyy-MM-dd HH:mm:ss}*" : string.Empty;
                sb.AppendLine($"## {heading}{timeTag}");
                sb.AppendLine();
                sb.AppendLine(text);
                sb.AppendLine();
                count++;
            }
        }

        if (count == 0)
            sb.AppendLine("*(No se encontraron mensajes de texto en este chat.)*");

        return sb.ToString();
    }

    public static void ExportToFile(CodexThread thread, string outputPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(outputPath));
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);
        File.WriteAllText(outputPath, RenderMarkdown(thread), Encoding.UTF8);
    }

    private static (string Role, string Text, DateTimeOffset? Timestamp)? TryExtractTurn(string line)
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

            var parts = new List<string>();
            if (payload.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in content.EnumerateArray())
                {
                    if (item.ValueKind == JsonValueKind.Object &&
                        item.TryGetProperty("text", out var t) &&
                        t.ValueKind == JsonValueKind.String)
                    {
                        var val = t.GetString()?.Trim();
                        if (!string.IsNullOrWhiteSpace(val) && !val.StartsWith("<", StringComparison.Ordinal))
                            parts.Add(val);
                    }
                }
            }

            if (parts.Count == 0)
                return null;

            DateTimeOffset? ts = null;
            if (root.TryGetProperty("timestamp", out var tsProp) &&
                tsProp.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(tsProp.GetString(), out var dto))
            {
                ts = dto;
            }

            return (role, string.Join("\n\n", parts), ts);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
