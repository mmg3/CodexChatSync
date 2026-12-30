using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Styling;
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
    private UpdateCheckResult? _availableUpdate;
    private bool _suppressFilterEvents;
    private string _sortColumn = "updated";
    private bool _sortDescending = true;

    public MainWindow()
    {
        InitializeComponent();
        _config = ConfigStore.Load();

        ApplyTheme(_config.ThemeVariant);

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
        UpdateSortHeaderLabels();
        LblVersion.Text = $"v{AppUpdateService.GetCurrentVersion()}";

        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        timer.Tick += (_, _) => UpdateCodexBanner();
        timer.Start();

        Opened += async (_, _) =>
        {
            await RefreshDataAsync();
            _ = CheckForAppUpdateInBackgroundAsync();
        };
    }

    private async Task CheckForAppUpdateInBackgroundAsync()
    {
        if (!_config.Updates.IsConfigured || !_config.Updates.CheckOnStartup)
            return;

        try
        {
            var result = await Task.Run(() =>
                AppUpdateService.CheckForUpdateAsync(_config.Updates, _config.GitHub.ProtectedToken));
            if (result.Success && result.UpdateAvailable)
            {
                _availableUpdate = result;
                LblUpdateBanner.Text = $"Nueva versión disponible: v{result.LatestVersion} (actual: v{result.CurrentVersion})";
                UpdateBanner.IsVisible = true;
                Log($"Nueva versión disponible en GitHub: v{result.LatestVersion}");
            }
        }
        catch
        {
            // Silent background check
        }
    }

    private async void OnApplyUpdateClick(object? sender, RoutedEventArgs e)
    {
        if (_availableUpdate is not { } update)
            return;

        var notesPreview = string.IsNullOrWhiteSpace(update.ReleaseNotes)
            ? string.Empty
            : $"\n\nNotas:\n{(update.ReleaseNotes.Length > 320 ? update.ReleaseNotes[..320] + "…" : update.ReleaseNotes)}";

        var confirmed = await DialogHelper.ConfirmAsync(
            this,
            $"Actualizar a v{update.LatestVersion}",
            $"Versión actual: v{update.CurrentVersion}\nNueva versión: v{update.LatestVersion}\nPaquete: {update.AssetName ?? "no compatible"}{notesPreview}\n\nLa aplicación se cerrará, aplicará la actualización y volverá a abrirse.",
            "Actualizar y reiniciar");

        if (!confirmed) return;

        if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl))
        {
            await DialogHelper.ShowWarningAsync(this, "Paquete no disponible", $"No se encontró un paquete para tu sistema ({AppUpdateService.GetCurrentRid()}).\nDescárgalo manualmente desde:\n{update.HtmlUrl}");
            return;
        }

        SetBusy(true);
        BtnApplyUpdate.IsEnabled = false;
        try
        {
            var progress = new Progress<string>(Log);
            var stagedDir = await Task.Run(() =>
                AppUpdateService.DownloadAndExtractUpdateAsync(update, _config.GitHub.ProtectedToken, progress));

            var exePath = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "CodexChatSync.exe" : "CodexChatSync");
            var appDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;

            AppUpdateService.LaunchUpdaterAndRestart(stagedDir, appDir, exePath);
            Close();
        }
        catch (Exception ex)
        {
            BtnApplyUpdate.IsEnabled = true;
            await DialogHelper.ShowErrorAsync(this, "Error al actualizar", ex.Message);
        }
        finally
        {
            SetBusy(false);
        }
    }

    private void OnToggleThemeClick(object? sender, RoutedEventArgs e)
    {
        var next = string.Equals(_config.ThemeVariant, "Dark", StringComparison.OrdinalIgnoreCase) ? "Light" : "Dark";
        _config.ThemeVariant = next;
        ApplyTheme(next);
        ConfigStore.Save(_config);
    }

    private void ApplyTheme(string variant)
    {
        var isDark = string.Equals(variant, "Dark", StringComparison.OrdinalIgnoreCase);
        if (Application.Current is not null)
            Application.Current.RequestedThemeVariant = isDark ? ThemeVariant.Dark : ThemeVariant.Light;
        BtnTheme.Content = isDark ? "☀ Claro" : "☾ Oscuro";
    }

    private async void OnRefreshClick(object? sender, RoutedEventArgs e) => await RefreshDataAsync();

    private async void OnSyncClick(object? sender, RoutedEventArgs e)
    {
        if (!_config.GitHub.IsConfigured)
        {
            var dlg = new GitHubSettingsWindow(_config);
            await dlg.ShowDialog(this);
            if (!dlg.Saved || !_config.GitHub.IsConfigured) return;
            UpdateHeaderBadge();
        }

        var selected = _checkedIds.Count > 0 ? new HashSet<string>(_checkedIds, StringComparer.OrdinalIgnoreCase) : null;
        var hasPullWork = _allItems
            .Where(i => selected is null || selected.Contains(i.ThreadId))
            .Any(i => i.Status is SyncItemStatus.RemoteOnly or SyncItemStatus.RemoteNewer or SyncItemStatus.Conflict);

        if (hasPullWork && CodexProcessDetector.IsCodexRunning())
        {
            await DialogHelper.ShowWarningAsync(
                this,
                "Codex en ejecución",
                "Hay chats remotos por importar y Codex Desktop está abierto.\nCiérralo antes de sincronizar para evitar corrupción de SQLite.");
            return;
        }

        var conflicts = _allItems
            .Where(i => (selected is null || selected.Contains(i.ThreadId)) && i.Status == SyncItemStatus.Conflict)
            .ToList();

        Dictionary<string, ConflictResolution>? resolutions = null;
        if (conflicts.Count > 0)
        {
            var cdlg = new ConflictResolutionWindow(conflicts);
            await cdlg.ShowDialog(this);
            if (!cdlg.Confirmed) return;
            resolutions = cdlg.Resolutions;
        }

        var label = selected is null ? "todos los chats con cambios pendientes" : $"{selected.Count} chat(s) seleccionado(s)";
        var confirmed = await DialogHelper.ConfirmAsync(
            this,
            "Sincronizar (Pull + Push)",
            $"¿Sincronizar {label} con {_config.GitHub.RepoFullName}@{_config.GitHub.Branch}?\nNunca se eliminarán chats locales ni remotos.",
            "Sincronizar");

        if (!confirmed) return;

        SetBusy(true);
        try
        {
            var options = new ImportOptions
            {
                CreateBackup = _config.AutoBackupBeforeImport,
                MaxBackupsToKeep = _config.MaxBackupsToKeep,
                UpdateStateDb = true,
                UpdateCatalogDb = _config.UpdateLocalCatalogDb,
                PathMappings = _config.PathMappings
            };
            var progress = new Progress<string>(Log);
            var result = await Task.Run(() => _orchestrator.SyncAsync(_config, options, selected, resolutions, progress));
            LogResult(result);
            if (result.Success)
                await RefreshDataAsync();
            else
                await DialogHelper.ShowErrorAsync(this, "Error en sincronización", string.Join("\n", result.Errors));
        }
        finally
        {
            SetBusy(false);
        }
    }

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
                MaxBackupsToKeep = _config.MaxBackupsToKeep,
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
                MaxBackupsToKeep = _config.MaxBackupsToKeep,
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
        var remoteCwds = _allItems
            .Select(i => i.Remote?.Cwd ?? i.Cwd)
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .ToList();
        var dlg = new PathMappingsWindow(_config, remoteCwds);
        await dlg.ShowDialog(this);
        if (dlg.Saved)
            Log($"Mapeos de ruta guardados ({_config.PathMappings.Count}).");
    }

    private async void OnBackupsClick(object? sender, RoutedEventArgs e)
    {
        var dlg = new BackupsWindow(_config);
        await dlg.ShowDialog(this);
    }

    private async void OnDoctorClick(object? sender, RoutedEventArgs e)
    {
        var home = _config.ResolveCodexHomePath();
        var store = await Task.Run(() => _orchestrator.LoadLocalStore(_config));
        var backups = CodexBackupService.ListBackups(home);
        var running = CodexProcessDetector.GetRunningProcesses();

        var report =
            $"Directorio Codex: {home} ({(Directory.Exists(home) ? "OK" : "NO EXISTE")})\n" +
            $"session_index.jsonl: {(store.HasSessionIndex ? "OK" : "No encontrado")}\n" +
            $"state_5.sqlite: {(store.HasStateDb ? "OK" : "No encontrado")}\n" +
            $"sqlite/codex.db: {(store.HasCatalogDb ? "OK" : "No encontrado")}\n" +
            $"Proyectos: {store.Projects.Count}\n" +
            $"Chats locales: {store.Threads.Count} ({store.Threads.Sum(t => t.Segments.Count)} segmentos, {ChatRowItem.FormatBytes(store.Threads.Sum(t => t.TotalSizeBytes))})\n" +
            $"Backups: {backups.Count} (límite automático: {_config.MaxBackupsToKeep})\n" +
            $"Codex en ejecución: {(running.Count == 0 ? "No (listo para importar)" : $"Sí ({string.Join(", ", running.Take(2))})")}\n" +
            $"GitHub: {(_config.GitHub.IsConfigured ? $"{_config.GitHub.RepoFullName}@{_config.GitHub.Branch}" : "No configurado")}\n" +
            $"Mapeos de ruta: {_config.PathMappings.Count}\n" +
            $"Configuración: {ConfigStore.GetDefaultConfigPath()}";

        await DialogHelper.ShowInfoAsync(this, "Diagnóstico de Codex Chat Sync", report);
    }

    private void OnSortHeaderClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string col }) return;
        if (_sortColumn == col) _sortDescending = !_sortDescending;
        else
        {
            _sortColumn = col;
            _sortDescending = col is "updated" or "size" or "segments";
        }
        UpdateSortHeaderLabels();
        ApplyFilter();
    }

    private void UpdateSortHeaderLabels()
    {
        string Label(string text, string key) =>
            _sortColumn == key ? $"{text} {(_sortDescending ? "▼" : "▲")}" : text;

        HdrStatus.Content = Label("Estado", "status");
        HdrTitle.Content = Label("Título del chat", "title");
        HdrProject.Content = Label("Proyecto", "project");
        HdrSegs.Content = Label("Seg.", "segments");
        HdrSize.Content = Label("Tamaño", "size");
        HdrUpdated.Content = Label("Actualizado", "updated");
    }

    private async void OnChatSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (LstChats.SelectedItem is not ChatRowItem row)
        {
            DetTitle.Text = "Selecciona un chat para ver sus detalles.";
            DetMeta.Text = string.Empty;
            DetCwd.Text = string.Empty;
            DetSegments.Text = string.Empty;
            DetPreview.Text = string.Empty;
            BtnCopyId.IsEnabled = false;
            BtnOpenCwd.IsEnabled = false;
            BtnExportMd.IsEnabled = false;
            return;
        }

        var item = row.Item;
        DetTitle.Text = item.DisplayTitle;
        var model = item.Local?.Model ?? item.Local?.ModelProvider ?? "-";
        var branch = !string.IsNullOrWhiteSpace(item.Local?.GitBranch) ? $" • rama: {item.Local.GitBranch}" : string.Empty;
        DetMeta.Text = $"{item.StatusLabel} • {item.DisplayProject} • {row.SizeText} • {row.UpdatedText}\nModelo: {model}{branch}";
        DetCwd.Text = string.IsNullOrWhiteSpace(item.Cwd) ? "(Sin ruta)" : item.Cwd;
        BtnCopyId.IsEnabled = true;
        BtnOpenCwd.IsEnabled = !string.IsNullOrWhiteSpace(item.Cwd) && Directory.Exists(PathMapping.StripExtendedPrefix(item.Cwd));
        BtnExportMd.IsEnabled = item.Local is not null;

        var segNames = item.Local?.Segments.Select(s => Path.GetFileName(s.RelativePath))
            ?? item.Remote?.Files.Select(f => Path.GetFileName(f.RelativePath))
            ?? [];
        DetSegments.Text = string.Join(Environment.NewLine, segNames);

        if (item.Local is not null)
        {
            DetPreview.Text = "Cargando vista previa...";
            var msgs = await Task.Run(() => ThreadPreviewReader.ReadPreview(item.Local, maxMessages: 6));
            if (LstChats.SelectedItem != row) return;
            if (msgs.Count == 0)
            {
                DetPreview.Text = "(Sin mensajes de texto visibles)";
            }
            else
            {
                var sb = new StringBuilder();
                foreach (var m in msgs)
                {
                    var label = m.Role == "user" ? "Tú" : "Codex";
                    sb.AppendLine($"[{label}] {m.Text}");
                    sb.AppendLine();
                }
                DetPreview.Text = sb.ToString().TrimEnd();
            }
        }
        else
        {
            DetPreview.Text = "(Chat solo en GitHub — haz Pull para ver los mensajes localmente.)";
        }
    }

    private async void OnCopyIdClick(object? sender, RoutedEventArgs e)
    {
        if (LstChats.SelectedItem is not ChatRowItem row || Clipboard is null) return;
        await Clipboard.SetTextAsync(row.ThreadId);
        Log($"ID copiado: {row.ThreadId}");
    }

    private async void OnCopyCwdClick(object? sender, RoutedEventArgs e)
    {
        if (LstChats.SelectedItem is not ChatRowItem row || Clipboard is null || string.IsNullOrWhiteSpace(row.Cwd)) return;
        await Clipboard.SetTextAsync(row.Cwd);
        Log($"Ruta copiada: {row.Cwd}");
    }

    private void OnOpenCwdClick(object? sender, RoutedEventArgs e)
    {
        if (LstChats.SelectedItem is not ChatRowItem row || string.IsNullOrWhiteSpace(row.Cwd)) return;
        var clean = PathMapping.StripExtendedPrefix(row.Cwd);
        if (!Directory.Exists(clean)) return;
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{clean}\"") { UseShellExecute = true });
            else if (OperatingSystem.IsLinux())
                Process.Start(new ProcessStartInfo("xdg-open", clean) { UseShellExecute = false });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open", clean) { UseShellExecute = false });
        }
        catch (Exception ex)
        {
            Log($"[AVISO] No se pudo abrir la carpeta: {ex.Message}");
        }
    }

    private async void OnExportMdClick(object? sender, RoutedEventArgs e)
    {
        if (LstChats.SelectedItem is not ChatRowItem row || row.Item.Local is not { } thread)
            return;

        var safeName = string.Join("_", thread.DisplayTitle.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        if (safeName.Length > 60) safeName = safeName[..60];
        if (string.IsNullOrWhiteSpace(safeName)) safeName = thread.Id;

        var file = await StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Exportar chat a Markdown",
            SuggestedFileName = $"{safeName}.md",
            DefaultExtension = "md",
            FileTypeChoices = [new FilePickerFileType("Markdown") { Patterns = ["*.md"] }]
        });

        if (file?.TryGetLocalPath() is not { } mdPath)
            return;

        try
        {
            await Task.Run(() => ThreadMarkdownExporter.ExportToFile(thread, mdPath));
            Log($"Chat exportado a Markdown: {mdPath}");
            await DialogHelper.ShowInfoAsync(this, "Exportar .md", $"Conversación exportada a:\n{mdPath}");
        }
        catch (Exception ex)
        {
            await DialogHelper.ShowErrorAsync(this, "Error al exportar .md", ex.Message);
        }
    }

    private void OnToggleSelectedRowClick(object? sender, RoutedEventArgs e)
    {
        if (LstChats.SelectedItem is ChatRowItem row)
            row.IsSelected = !row.IsSelected;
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
                var (local, remote, diff, usedCache) = await Task.Run(() => _orchestrator.GetGitHubStatusCachedAsync(_config));
                _allItems = diff;
                var cacheTag = usedCache ? " (ETag caché 304)" : string.Empty;
                Log($"Listo: {local.Threads.Count} chat(s) locales, {remote.Threads.Count} en GitHub{cacheTag}.");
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
                        i.ThreadId.Contains(search, StringComparison.OrdinalIgnoreCase));

        IEnumerable<SyncDiffItem> sorted = _sortColumn switch
        {
            "status" => _sortDescending ? filtered.OrderByDescending(i => i.StatusLabel) : filtered.OrderBy(i => i.StatusLabel),
            "title" => _sortDescending ? filtered.OrderByDescending(i => i.DisplayTitle, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.DisplayTitle, StringComparer.OrdinalIgnoreCase),
            "project" => _sortDescending ? filtered.OrderByDescending(i => i.DisplayProject, StringComparer.OrdinalIgnoreCase) : filtered.OrderBy(i => i.DisplayProject, StringComparer.OrdinalIgnoreCase),
            "segments" => _sortDescending ? filtered.OrderByDescending(i => i.Local?.Segments.Count ?? i.Remote?.SegmentCount ?? 0) : filtered.OrderBy(i => i.Local?.Segments.Count ?? i.Remote?.SegmentCount ?? 0),
            "size" => _sortDescending ? filtered.OrderByDescending(i => i.SizeBytes) : filtered.OrderBy(i => i.SizeBytes),
            _ => _sortDescending ? filtered.OrderByDescending(i => i.LatestTimestampUtc) : filtered.OrderBy(i => i.LatestTimestampUtc)
        };

        _visibleRows.Clear();
        foreach (var item in sorted)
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
            $"Divergencias: {_allItems.Count(i => i.Status == SyncItemStatus.Conflict)}   •   " +
            $"Sincronizados: {_allItems.Count(i => i.Status == SyncItemStatus.UpToDate)}";
    }

    private void SetBusy(bool busy)
    {
        ProgressBusy.IsVisible = busy;
        BtnRefresh.IsEnabled = !busy;
        BtnSync.IsEnabled = !busy;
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
