using System.Text.Json;
using CodexChatSync.Core.Models;

namespace CodexChatSync.Core.Sync;

public static class ConfigStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    public static string GetDefaultConfigPath()
    {
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        return Path.Combine(appData, "CodexChatSync", "config.json");
    }

    public static SyncConfig Load(string? configPath = null)
    {
        var path = configPath ?? GetDefaultConfigPath();
        if (!File.Exists(path))
            return new SyncConfig();

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<SyncConfig>(json, JsonOptions) ?? new SyncConfig();
        }
        catch
        {
            return new SyncConfig();
        }
    }

    public static void Save(SyncConfig config, string? configPath = null)
    {
        var path = configPath ?? GetDefaultConfigPath();
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var json = JsonSerializer.Serialize(config, JsonOptions);
        var temp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        File.WriteAllText(temp, json);
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }
            catch
            {
                // Ignore if filesystem does not support POSIX permissions
            }
        }
        File.Move(temp, path, overwrite: true);
    }
}
