using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using CodexChatSync.App.Models;
using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;

namespace CodexChatSync.App;

public partial class BackupsWindow : Window
{
    private readonly SyncConfig _config;
    private readonly ObservableCollection<BackupRow> _rows = [];

    public BackupsWindow() : this(new SyncConfig()) { }

    public BackupsWindow(SyncConfig config)
    {
        InitializeComponent();
        _config = config;
        LstBackups.ItemsSource = _rows;
        Reload();
    }

    private void Reload()
    {
        _rows.Clear();
        foreach (var b in CodexBackupService.ListBackups(_config.ResolveCodexHomePath()))
        {
            _rows.Add(new BackupRow
            {
                Id = b.Id,
                FileCount = b.Files.Count,
                SizeText = ChatRowItem.FormatBytes(b.TotalSizeBytes),
                DateText = b.CreatedAtUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            });
        }
    }

    private async void OnPruneClick(object? sender, RoutedEventArgs e)
    {
        var keep = Math.Max(1, _config.MaxBackupsToKeep);
        var removed = CodexBackupService.PruneOldBackups(_config.ResolveCodexHomePath(), keep);
        Reload();
        await DialogHelper.ShowInfoAsync(
            this,
            "Limpieza de backups",
            removed > 0
                ? $"Se eliminaron {removed} backup(s) antiguos (conservando los últimos {keep})."
                : $"No hay backups antiguos por eliminar (límite configurado: {keep}).");
    }

    private void OnCreateClick(object? sender, RoutedEventArgs e)
    {
        CodexBackupService.CreateBackup(_config.ResolveCodexHomePath(), "manual");
        Reload();
    }

    private async void OnRestoreClick(object? sender, RoutedEventArgs e)
    {
        if (LstBackups.SelectedItem is not BackupRow selected)
            return;

        if (CodexProcessDetector.IsCodexRunning())
        {
            await DialogHelper.ShowWarningAsync(this, "Codex en ejecución", "Cierra Codex Desktop antes de restaurar un backup.");
            return;
        }

        var ok = await DialogHelper.ConfirmAsync(
            this,
            "Restaurar backup",
            $"¿Restaurar el backup '{selected.Id}'?\nSe sobrescribirán session_index.jsonl y las bases SQLite de índice actuales.",
            "Restaurar");

        if (!ok) return;

        try
        {
            CodexBackupService.RestoreBackup(_config.ResolveCodexHomePath(), selected.Id);
            await DialogHelper.ShowInfoAsync(this, "Listo", "Backup restaurado correctamente.");
        }
        catch (Exception ex)
        {
            await DialogHelper.ShowErrorAsync(this, "Error", ex.Message);
        }
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();
}
