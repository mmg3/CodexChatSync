using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CodexChatSync.App.Models;
using CodexChatSync.Core.Models;

namespace CodexChatSync.App;

public partial class ZipImportWindow : Window
{
    private readonly SyncConfig _config;
    private readonly ObservableCollection<ZipEntryRow> _rows = [];

    public bool Confirmed { get; private set; }
    public bool DryRun => ChkDryRun.IsChecked == true;
    public HashSet<string> SelectedThreadIds { get; private set; } = new(StringComparer.OrdinalIgnoreCase);

    public ZipImportWindow() : this(new SyncConfig(), "package.zip", new SyncManifest()) { }

    public ZipImportWindow(SyncConfig config, string zipPath, SyncManifest manifest)
    {
        InitializeComponent();
        _config = config;

        Title = $"Importar desde ZIP — {Path.GetFileName(zipPath)}";
        LblHeader.Text = $"Paquete creado desde '{manifest.SourceMachine}' el {manifest.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm}  •  {manifest.Threads.Count} chat(s)";

        foreach (var e in manifest.Threads.Values.OrderByDescending(x => x.UpdatedAtMs))
        {
            var proj = !string.IsNullOrWhiteSpace(e.ProjectName)
                ? e.ProjectName!
                : Path.GetFileName(e.Cwd.TrimEnd('\\', '/'));

            _rows.Add(new ZipEntryRow
            {
                ThreadId = e.Id,
                Title = e.Title.ReplaceLineEndings(" ").Trim(),
                Project = string.IsNullOrWhiteSpace(proj) ? "(Sin proyecto)" : proj,
                Segments = e.SegmentCount,
                Cwd = e.Cwd
            });
        }

        LstEntries.ItemsSource = _rows;
    }

    private async void OnMappingsClick(object? sender, RoutedEventArgs e)
    {
        var cwds = _rows.Select(r => r.Cwd).Where(c => !string.IsNullOrWhiteSpace(c)).ToList();
        var dlg = new PathMappingsWindow(_config, cwds);
        await dlg.ShowDialog(this);
    }

    private async void OnImportClick(object? sender, RoutedEventArgs e)
    {
        var selected = _rows
            .Where(r => r.IsSelected)
            .Select(r => r.ThreadId)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (selected.Count == 0)
        {
            await DialogHelper.ShowInfoAsync(this, Title ?? "Importar", "Selecciona al menos un chat para importar.");
            return;
        }

        SelectedThreadIds = selected;
        Confirmed = true;
        Close();
    }

    private void OnCancelClick(object? sender, RoutedEventArgs e) => Close();
}
