using System.Diagnostics;

namespace CodexChatSync.Core.Codex;

public static class CodexProcessDetector
{
    private static readonly HashSet<string> WatchedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "codex",
        "codex-desktop",
        "codex-code-mode-host",
        "codex-code-mode",
        "codex-computer-use-swift"
    };

    public static IReadOnlyList<string> GetRunningProcesses()
    {
        var found = new List<string>();
        foreach (var process in Process.GetProcesses())
        {
            try
            {
                if (WatchedNames.Contains(process.ProcessName))
                    found.Add($"{process.ProcessName} (PID {process.Id})");
            }
            catch
            {
                // Ignore inaccessible processes
            }
            finally
            {
                process.Dispose();
            }
        }
        return found;
    }

    public static bool IsCodexRunning() => GetRunningProcesses().Count > 0;
}
