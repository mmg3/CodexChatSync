using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Security;
using CodexChatSync.Core.Sync;

namespace CodexChatSync.App;

public partial class GitHubSettingsWindow : Window
{
    private readonly SyncConfig _config;

    public bool Saved { get; private set; }

    public GitHubSettingsWindow() : this(new SyncConfig()) { }

    public GitHubSettingsWindow(SyncConfig config)
    {
        InitializeComponent();
        _config = config;

        TxtOwner.Text = config.GitHub.Owner;
        TxtRepo.Text = config.GitHub.Repo;
        TxtBranch.Text = string.IsNullOrWhiteSpace(config.GitHub.Branch) ? "main" : config.GitHub.Branch;
        TxtBasePath.Text = config.GitHub.BasePath;
        TxtToken.PlaceholderText = string.IsNullOrWhiteSpace(config.GitHub.ProtectedToken)
            ? "ghp_... o github_pat_..."
            : "(Token guardado — dejar vacío para conservar)";
        ChkBackup.IsChecked = config.AutoBackupBeforeImport;
        ChkCatalog.IsChecked = config.UpdateLocalCatalogDb;
        TxtUpdOwner.Text = config.Updates.Owner;
        TxtUpdRepo.Text = config.Updates.Repo;
        ChkCheckUpdates.IsChecked = config.Updates.CheckOnStartup;
    }

    private GitHubSyncSettings BuildCandidate() => new()
    {
        Owner = (TxtOwner.Text ?? string.Empty).Trim(),
        Repo = (TxtRepo.Text ?? string.Empty).Trim(),
        Branch = string.IsNullOrWhiteSpace(TxtBranch.Text) ? "main" : TxtBranch.Text.Trim(),
        BasePath = (TxtBasePath.Text ?? string.Empty).Trim(),
        ApiBaseUrl = _config.GitHub.ApiBaseUrl,
        ProtectedToken = !string.IsNullOrWhiteSpace(TxtToken.Text)
            ? SecretProtector.Protect(TxtToken.Text.Trim())
            : _config.GitHub.ProtectedToken
    };

    private async void OnTestClick(object? sender, RoutedEventArgs e)
    {
        var candidate = BuildCandidate();
        if (!candidate.IsConfigured)
        {
            LblStatus.Foreground = new SolidColorBrush(Color.Parse("#B91C1C"));
            LblStatus.Text = "Completa owner, repo y token (o define CODEX_SYNC_GITHUB_TOKEN) para probar.";
            return;
        }

        BtnTest.IsEnabled = false;
        LblStatus.Foreground = new SolidColorBrush(Color.Parse("#334155"));
        LblStatus.Text = "Probando conexión con GitHub...";
        try
        {
            using var transport = new GitHubApiTransport(candidate);
            var (ok, msg) = await transport.TestConnectionAsync();
            LblStatus.Foreground = new SolidColorBrush(Color.Parse(ok ? "#15803D" : "#B91C1C"));
            LblStatus.Text = msg;
        }
        finally
        {
            BtnTest.IsEnabled = true;
        }
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        _config.GitHub = BuildCandidate();
        _config.AutoBackupBeforeImport = ChkBackup.IsChecked == true;
        _config.UpdateLocalCatalogDb = ChkCatalog.IsChecked == true;
        var rawUpdOwner = (TxtUpdOwner.Text ?? string.Empty).Trim();
        var rawUpdRepo = (TxtUpdRepo.Text ?? string.Empty).Trim();
        if (rawUpdOwner.StartsWith("https://github.com/", StringComparison.OrdinalIgnoreCase) ||
            rawUpdOwner.StartsWith("http://github.com/", StringComparison.OrdinalIgnoreCase))
        {
            var uriParts = new Uri(rawUpdOwner).AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (uriParts.Length >= 1) rawUpdOwner = uriParts[0];
            if (uriParts.Length >= 2 && string.IsNullOrWhiteSpace(rawUpdRepo)) rawUpdRepo = uriParts[1].Replace(".git", "", StringComparison.OrdinalIgnoreCase);
        }

        _config.Updates.Owner = rawUpdOwner;
        _config.Updates.Repo = rawUpdRepo;
        _config.Updates.CheckOnStartup = ChkCheckUpdates.IsChecked == true;
        ConfigStore.Save(_config);
        Saved = true;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
