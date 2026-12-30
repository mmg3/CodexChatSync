using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CodexChatSync.App.Models;
using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Sync;

namespace CodexChatSync.App;

public partial class PathMappingsWindow : Window
{
    private readonly SyncConfig _config;
    private readonly IReadOnlyList<string> _candidateCwds;
    private readonly ObservableCollection<PathMappingRow> _rows = [];

    public bool Saved { get; private set; }

    public PathMappingsWindow() : this(new SyncConfig()) { }

    public PathMappingsWindow(SyncConfig config, IReadOnlyList<string>? candidateCwds = null)
    {
        InitializeComponent();
        _config = config;
        _candidateCwds = candidateCwds ?? [];

        foreach (var m in config.PathMappings)
        {
            _rows.Add(new PathMappingRow
            {
                Enabled = m.Enabled,
                SourcePrefix = m.SourcePrefix,
                TargetPrefix = m.TargetPrefix
            });
        }

        LstMappings.ItemsSource = _rows;
    }

    private async void OnAutoDetectClick(object? sender, RoutedEventArgs e)
    {
        var current = _rows
            .Where(r => !string.IsNullOrWhiteSpace(r.SourcePrefix))
            .Select(r => new PathMapping { SourcePrefix = r.SourcePrefix, TargetPrefix = r.TargetPrefix })
            .ToList();

        var suggestions = PathMappingAutoDetector.SuggestMappings(_candidateCwds, current);
        if (suggestions.Count == 0)
        {
            await DialogHelper.ShowInfoAsync(this, "Autodetectar rutas", "No se detectaron rutas de otro usuario/equipo pendientes de mapear.");
            return;
        }

        foreach (var s in suggestions)
        {
            _rows.Add(new PathMappingRow
            {
                Enabled = true,
                SourcePrefix = s.SourcePrefix,
                TargetPrefix = s.TargetPrefix
            });
        }
    }

    private void OnAddClick(object? sender, RoutedEventArgs e) =>
        _rows.Add(new PathMappingRow { Enabled = true });

    private void OnExampleClick(object? sender, RoutedEventArgs e)
    {
        var docs = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Documents");
        _rows.Add(new PathMappingRow
        {
            Enabled = true,
            SourcePrefix = OperatingSystem.IsWindows() ? "/home/usuario/Documents" : @"C:\Users\usuario\Documents",
            TargetPrefix = docs
        });
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        if (LstMappings.SelectedItem is PathMappingRow row)
            _rows.Remove(row);
    }

    private void OnSaveClick(object? sender, RoutedEventArgs e)
    {
        _config.PathMappings = _rows
            .Where(r => !string.IsNullOrWhiteSpace(r.SourcePrefix) && !string.IsNullOrWhiteSpace(r.TargetPrefix))
            .Select(r => new PathMapping
            {
                Enabled = r.Enabled,
                SourcePrefix = r.SourcePrefix.Trim(),
                TargetPrefix = r.TargetPrefix.Trim()
            })
            .ToList();

        ConfigStore.Save(_config);
        Saved = true;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
