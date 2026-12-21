using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using CodexChatSync.App.Models;
using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Sync;

namespace CodexChatSync.App;

public partial class MainWindow : Window
{
    private readonly SyncOrchestrator _orchestrator = new();
    private readonly SyncConfig _config;
    private readonly ObservableCollection<ChatRowItem> _visibleRows = [];
    private readonly HashSet<string> _checkedIds = new(StringComparer.OrdinalIgnoreCase);

    private List<SyncDiffItem> _allItems = [];
    private bool _suppressFilterEvents;

    public MainWindow()
    {
        InitializeComponent();
        _config = ConfigStore.Load();

        LstChats.ItemsSource = _visibleRows;

        _suppressFilterEvents = true;
        CboStatus.ItemsSource = new[]
        {
            "Todos los estados",
            "Solo local",
            "Local más reciente",
            "Solo remoto",
            "Remoto más reciente",
            "Sincronizado",
            "Divergencia"
        };
        CboStatus.SelectedIndex = 0;
        ChkArchived.IsChecked = _config.IncludeArchivedByDefault;
        _suppressFilterEvents = false;

        UpdateHeaderBadge();
        UpdateCodexBanner();

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => UpdateCodexBanner();
        timer.Start();

        Opened += async (_, _) => await RefreshDataAsync();
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) => await RefreshDataAsync();

    private async void OnPushClick(object? sender, RoutedEventArgs e)
    {
        if (!_config.GitHub.IsConfigured)
        {
            var dlg = new GitHubSettingsWindow(_config);
            await dlg.ShowDialog(this);
            if (!dlg.Saved || !_config.GitHub.IsConfigured) return;
            UpdateHeaderBadge();
        }

        var selected = _checkedIds.Count > 0 ? new HashSet<string>(_checkedIds, StringComparer.OrdinalIgnoreCase) : null;
        var label = selected is null ? "todos los chats locales nuevos/modificados" : $"{selected.Count} chat(s) seleccionado(s)";
        var confirmed = await DialogHelper.ConfirmAsync(
            this,
            "Push a GitHub",
            $"¿Subir {label} a {_config.GitHub.RepoFullName}@{_config.GitHub.Branch}?",
            "Subir");

        if (!confirmed) return;

        SetBusy(true);
        try
        {
            var progress = new Progress<string>(Log);
            var result = await Task.Run(() => _orchestrator.PushToGitHubAsync(_config, selected, pushOnlyChanged: true, progress: progress));
            LogResult(result);
            if (result.Success)
                await RefreshDataAsync();
            else
                await DialogHelper.ShowErrorAsync(this, "Error en Push", string.Join("\n", result.Errors));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnPullClick(object? sender, RoutedEventArgs e)
    {
        if (!_config.GitHub.IsConfigured)
        {
            await DialogHelper.ShowInfoAsync(this, "GitHub no configurado", "Configura primero tu repositorio de GitHub en 'GitHub...'.");
            return;
        }

        if (CodexProcessDetector.IsCodexRunning())
        {
            await DialogHelper.ShowWarningAsync(
                this,
                "Codex en ejecución",
                "Codex Desktop está en ejecución.\nCiérralo antes de hacer Pull para evitar corrupción de SQLite.");
            return;
        }

        var selected = _checkedIds.Count > 0 ? new HashSet<string>(_checkedIds, StringComparer.OrdinalIgnoreCase) : null;
        var label = selected is null ? "todos los chats remotos nuevos/actualizados" : $"{selected.Count} chat(s) seleccionado(s)";
        var confirmed = await DialogHelper.ConfirmAsync(
            this,
            "Pull desde GitHub",
            $"¿Bajar e importar {label} desde GitHub?\nSe creará un backup automático antes de modificar los índices.",
            "Bajar e importar");

        if (!confirmed) return;

        SetBusy(true);
        try
        {
            var options = new ImportOptions
            {
                CreateBackup = _config.AutoBackupBeforeImport,
                UpdateStateDb = true,
                UpdateCatalogDb = _config.UpdateLocalCatalogDb,
                PathMappings = _config.PathMappings
            };
            var progress = new Progress<string>(Log);
            var result = await Task.Run(() => _orchestrator.PullFromGitHubAsync(_config, options, selected, pullOnlyRemoteUpdates: true, progress: progress));
            LogResult(result);
            if (result.Success)
                await RefreshDataAsync();
            else
                await DialogHelper.ShowErrorAsync(this, "Error en Pull", string.Join("\n", result.Errors));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        var selected = _checkedIds.Count > 0 ? new HashSet<string>(_checkedIds, StringComparer.OrdinalIgnoreCase) : null;
        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = selected is null ? "Exportar todos los chats locales" : $"Exportar {selected.Count} chat(s) seleccionado(s)",
            SuggestedFileName = $"codex-chats-{DateTime.Now:yyyyMMdd-HHmm}.zip",
            DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("Paquete ZIP") { Patterns = ["*.zip"] }]
        });

        if (file?.TryGetLocalPath() is not { } zipPath)
            return;

        SetBusy(true);
        try
        {
            var progress = new Progress<string>(Log);
            var result = await Task.Run(() => _orchestrator.ExportToZip(_config, zipPath, selected, progress: progress));
            LogResult(result);
            if (result.Success)
                await DialogHelper.ShowInfoAsync(this, "Exportar ZIP", $"Exportados {result.ProcessedCount} chat(s) a:\n{zipPath}");
            else
                await DialogHelper.ShowErrorAsync(this, "Exportar ZIP", string.Join("\n", result.Errors));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnImportClick(object? sender, RoutedEventArgs e)
    {
        var files = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Seleccionar paquete de chats para importar",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Paquete ZIP") { Patterns = ["*.zip"] }]
        });

        var zipPath = files.FirstOrDefault()?.TryGetLocalPath();
        if (string.IsNullOrWhiteSpace(zipPath))
            return;

        SyncManifest manifest;
        try
        {
            manifest = ZipBundleTransport.ReadManifest(zipPath);
        }
        catch (Exception ex)
        {
            await DialogHelper.ShowErrorAsync(this, "ZIP inválido", ex.Message);
            return;
        }

        var dlg = new ZipImportWindow(_config, zipPath, manifest);
        await dlg.ShowDialog(this);
        if (!dlg.Confirmed) return;

        if (!dlg.DryRun && CodexProcessDetector.IsCodexRunning())
        {
            await DialogHelper.ShowWarningAsync(
                this,
                "Codex en ejecución",
                "Codex Desktop está en ejecución.\nCiérralo antes de importar (o activa 'Simulación / Dry-run').");
            return;
        }

        SetBusy(true);
        try
        {
            var options = new ImportOptions
            {
                DryRun = dlg.DryRun,
                CreateBackup = _config.AutoBackupBeforeImport,
                UpdateStateDb = true,
                UpdateCatalogDb = _config.UpdateLocalCatalogDb,
                PathMappings = _config.PathMappings
            };
            var progress = new Progress<string>(Log);
            var result = await Task.Run(() => _orchestrator.ImportFromZip(_config, zipPath, options, dlg.SelectedThreadIds, progress: progress));
            LogResult(result);
            if (result.Success && !dlg.DryRun)
                await RefreshDataAsync();
            else if (!result.Success)
                await DialogHelper.ShowErrorAsync(this, "Error al importar", string.Join("\n", result.Errors));
        }
        finally
        {
            SetBusy(false);
        }
    }

    private async void OnGitHubClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new GitHubSettingsWindow(_config);
        await dlg.ShowDialog(this);
        if (dlg.Saved)
        {
            UpdateHeaderBadge();
            await RefreshDataAsync();
        }
    }

    private async void OnMappingsClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new PathMappingsWindow(_config);
        await dlg.ShowDialog(this);
        if (dlg.Saved)
            Log($"Mapeos de ruta guardados ({_config.PathMappings.Count}).");
    }

    private async void OnBackupsClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new BackupsWindow(_config);
        await dlg.ShowDialog(this);
    }

    private void OnFilterChanged(object? sender, RoutedEventArgs e)
    {
        if (_suppressFilterEvents) return;
        ApplyFilter();
    }

    private void OnSelectAllClick(object? sender, RoutedEventArgs e) => SetSelection(_ => true);
    private void OnSelectNoneClick(object? sender, RoutedEventArgs e)
    {
        _checkedIds.Clear();
        ApplyFilter();
    }
    private void OnSelectPushClick(object? sender, RoutedEventArgs e) =>
        SetSelection(i => i.Status is SyncItemStatus.LocalOnly or SyncItemStatus.LocalNewer);
    private void OnSelectPullClick(object? sender, RoutedEventArgs e) =>
        SetSelection(i => i.Status is SyncItemStatus.RemoteOnly or SyncItemStatus.RemoteNewer);

    private async Task RefreshDataAsync()
    {
        SetBusy(true);
        try
        {
            UpdateCodexBanner();
            UpdateHeaderBadge();

            if (_config.GitHub.IsConfigured)
            {
                Log($"Consultando chats locales y GitHub ({_config.GitHub.RepoFullName}@{_config.GitHub.Branch})...");
                var (local, remote, diff) = await Task.Run(() => _orchestrator.GetGitHubStatusAsync(_config));
                _allItems = diff;
                Log($"Listo: {local.Threads.Count} chat(s) locales, {remote.Threads.Count} en GitHub.");
                foreach (var w in local.Warnings) Log($"[AVISO] {w}");
            }
            else
            {
                Log("Leyendo chats locales (GitHub aún no configurado — puedes usar ZIP o pulsar 'GitHub...')...");
                var local = await Task.Run(() => _orchestrator.LoadLocalStore(_config));
                _allItems = local.Threads.Select(t => new SyncDiffItem
                {
                    ThreadId = t.Id,
                    Status = SyncItemStatus.LocalOnly,
                    Local = t,
                    Reason = "GitHub no configurado"
                }).ToList();
                Log($"Listo: {local.Threads.Count} chat(s) locales encontrados.");
                foreach (var w in local.Warnings) Log($"[AVISO] {w}");
            }

            PopulateProjectFilter();
            ApplyFilter();
        }
        catch (Exception ex)
        {
            Log($"[ERROR] {ex.Message}");
            await DialogHelper.ShowErrorAsync(this, "Error al actualizar", ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void PopulateProjectFilter()
    {
        _suppressFilterEvents = true;
        var prev = CboProject.SelectedItem as string;
        var items = new List<string> { "Todos los proyectos" };
        items.AddRange(_allItems
            .Select(i => i.DisplayProject)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase));

        CboProject.ItemsSource = items;
        CboProject.SelectedItem = prev is not null && items.Contains(prev) ? prev : items[0];
        _suppressFilterEvents = false;
    }

    private void ApplyFilter()
    {
        var search = (TxtSearch.Text ?? string.Empty).Trim();
        var project = CboProject.SelectedIndex > 0 ? CboProject.SelectedItem as string : null;
        var statusFilter = CboStatus.SelectedIndex > 0 ? CboStatus.SelectedItem as string : null;
        var showArchived = ChkArchived.IsChecked == true;

        var filtered = _allItems
            .Where(i => showArchived || !i.Archived)
            .Where(i => string.IsNullOrWhiteSpace(project) || string.Equals(i.DisplayProject, project, StringComparison.OrdinalIgnoreCase))
            .Where(i => string.IsNullOrWhiteSpace(statusFilter) || string.Equals(i.StatusLabel, statusFilter, StringComparison.OrdinalIgnoreCase))
            .Where(i => string.IsNullOrWhiteSpace(search) ||
                        i.DisplayTitle.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        i.DisplayProject.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        i.Cwd.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                        i.ThreadId.Contains(search, StringComparison.OrdinalIgnoreCase))
            .ToList();

        _visibleRows.Clear();
        foreach (var item in filtered)
        {
            _visibleRows.Add(new ChatRowItem(item, _checkedIds.Contains(item.ThreadId), row =>
            {
                if (row.IsSelected) _checkedIds.Add(row.ThreadId);
                else _checkedIds.Remove(row.ThreadId);
                UpdateSummaryLabel();
            }));
        }

        UpdateSummaryLabel();
    }

    private void SetSelection(Func<SyncDiffItem, bool> predicate)
    {
        foreach (var item in _allItems)
        {
            if (predicate(item)) _checkedIds.Add(item.ThreadId);
            else _checkedIds.Remove(item.ThreadId);
        }
        ApplyFilter();
    }

    private void UpdateCodexBanner()
    {
        var running = CodexProcessDetector.GetRunningProcesses();
        CodexBanner.IsVisible = running.Count > 0;
        if (running.Count > 0)
            LblCodexBanner.Text = $"⚠ Codex Desktop está en ejecución ({string.Join(", ", running.Take(2))}). Puedes hacer Push/Exportar, pero ciérralo antes de hacer Pull o Importar.";
    }

    private void UpdateHeaderBadge()
    {
        LblHeaderBadge.Text = _config.GitHub.IsConfigured
            ? $"GitHub: {_config.GitHub.RepoFullName}@{_config.GitHub.Branch}"
            : "GitHub: Sin configurar (modo local / ZIP)";
    }

    private void UpdateSummaryLabel()
    {
        LblSummary.Text =
            $"Mostrando: {_visibleRows.Count} de {_allItems.Count} chat(s)   •   " +
            $"Seleccionados: {_checkedIds.Count}   •   " +
            $"Solo local: {_allItems.Count(i => i.Status == SyncItemStatus.LocalOnly)}   •   " +
            $"Solo remoto: {_allItems.Count(i => i.Status == SyncItemStatus.RemoteOnly)}   •   " +
            $"Sincronizados: {_allItems.Count(i => i.Status == SyncItemStatus.UpToDate)}";
    }

    private void SetBusy(bool busy)
    {
        ProgressBusy.IsVisible = busy;
        BtnRefresh.IsEnabled = !busy;
        BtnPush.IsEnabled = !busy;
        BtnPull.IsEnabled = !busy;
        BtnExport.IsEnabled = !busy;
        BtnImport.IsEnabled = !busy;
        BtnGitHub.IsEnabled = !busy;
    }

    private void Log(string message)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => Log(message));
            return;
        }
        TxtLog.Text = (TxtLog.Text ?? string.Empty) + $"[{DateTime.Now:HH:mm:ss}] {message}{Environment.NewLine}";
        TxtLog.CaretIndex = TxtLog.Text.Length;
    }

    private void LogResult(SyncOperationResult result)
    {
        foreach (var m in result.Messages) Log(m);
        foreach (var w in result.Warnings) Log($"[AVISO] {w}");
        foreach (var e in result.Errors) Log($"[ERROR] {e}");
    }
}
