using System.Text.Json.Serialization;

namespace CodexChatSync.Core.Models;

/// <summary>
/// Persisted user configuration stored in %APPDATA%\CodexChatSync\config.json.
/// </summary>
public sealed class SyncConfig
{
    [JsonPropertyName("codexHomePath")]
    public string? CodexHomePath { get; set; }

    [JsonPropertyName("gitHub")]
    public GitHubSyncSettings GitHub { get; set; } = new();

    [JsonPropertyName("updates")]
    public AppUpdateSettings Updates { get; set; } = new();

    [JsonPropertyName("pathMappings")]
    public List<PathMapping> PathMappings { get; set; } = [];

    [JsonPropertyName("updateLocalCatalogDb")]
    public bool UpdateLocalCatalogDb { get; set; } = true;

    [JsonPropertyName("autoBackupBeforeImport")]
    public bool AutoBackupBeforeImport { get; set; } = true;

    [JsonPropertyName("maxBackupsToKeep")]
    public int MaxBackupsToKeep { get; set; } = 10;

    [JsonPropertyName("includeArchivedByDefault")]
    public bool IncludeArchivedByDefault { get; set; } = true;

    [JsonPropertyName("themeVariant")]
    public string ThemeVariant { get; set; } = "Light";

    [JsonPropertyName("lastSyncAtUtc")]
    public DateTimeOffset? LastSyncAtUtc { get; set; }

    public string ResolveCodexHomePath() =>
        !string.IsNullOrWhiteSpace(CodexHomePath)
            ? CodexHomePath!
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");
}

public sealed class GitHubSyncSettings
{
    [JsonPropertyName("owner")]
    public string Owner { get; set; } = string.Empty;

    [JsonPropertyName("repo")]
    public string Repo { get; set; } = string.Empty;

    [JsonPropertyName("branch")]
    public string Branch { get; set; } = "main";

    /// <summary>Optional subfolder prefix inside the repository (empty means root).</summary>
    [JsonPropertyName("basePath")]
    public string BasePath { get; set; } = string.Empty;

    /// <summary>GitHub PAT encrypted with Windows DPAPI when persisted.</summary>
    [JsonPropertyName("protectedToken")]
    public string? ProtectedToken { get; set; }

    [JsonPropertyName("apiBaseUrl")]
    public string ApiBaseUrl { get; set; } = "https://api.github.com";

    [JsonPropertyName("lastManifestETag")]
    public string? LastManifestETag { get; set; }

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Owner) &&
        !string.IsNullOrWhiteSpace(Repo) &&
        (!string.IsNullOrWhiteSpace(ProtectedToken) ||
         !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("CODEX_SYNC_GITHUB_TOKEN")));

    [JsonIgnore]
    public string RepoFullName => $"{Owner.Trim()}/{Repo.Trim()}";
}

public sealed class AppUpdateSettings
{
    [JsonPropertyName("owner")]
    public string Owner { get; set; } = string.Empty;

    [JsonPropertyName("repo")]
    public string Repo { get; set; } = string.Empty;

    [JsonPropertyName("checkOnStartup")]
    public bool CheckOnStartup { get; set; } = true;

    [JsonPropertyName("apiBaseUrl")]
    public string ApiBaseUrl { get; set; } = "https://api.github.com";

    [JsonIgnore]
    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(Owner) &&
        !string.IsNullOrWhiteSpace(Repo);

    [JsonIgnore]
    public string RepoFullName => $"{Owner.Trim()}/{Repo.Trim()}";
}
