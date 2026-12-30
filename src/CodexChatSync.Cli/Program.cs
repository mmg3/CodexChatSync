using CodexChatSync.Core.Codex;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Security;
using CodexChatSync.Core.Sync;

Console.OutputEncoding = System.Text.Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
{
    PrintHelp();
    return 0;
}

var command = args[0].ToLowerInvariant();
var parsed = ParseArgs(args.Skip(1).ToArray());
var config = ConfigStore.Load(parsed.Get("config"));

if (parsed.Get("codex-home") is { } customHome)
    config.CodexHomePath = customHome;

var orchestrator = new SyncOrchestrator();

try
{
    return command switch
    {
        "doctor" => RunDoctor(config, orchestrator),
        "list" => RunList(config, orchestrator, parsed),
        "config" => await RunConfigAsync(config, parsed),
        "map" => RunMap(config, parsed),
        "status" => await RunStatusAsync(config, orchestrator, parsed),
        "sync" => await RunSyncAsync(config, orchestrator, parsed),
        "push" => await RunPushAsync(config, orchestrator, parsed),
        "pull" => await RunPullAsync(config, orchestrator, parsed),
        "export" => RunExport(config, orchestrator, parsed),
        "export-md" => RunExportMarkdown(config, orchestrator, parsed),
        "import" => RunImport(config, orchestrator, parsed),
        "backups" => RunBackups(config),
        "restore" => RunRestore(config, parsed),
        "update" => await RunUpdateAsync(config, parsed),
        _ => UnknownCommand(command)
    };
}
catch (Exception ex)
{
    WriteError(ex.Message);
    return 1;
}

static int UnknownCommand(string cmd)
{
    WriteError($"Comando desconocido: '{cmd}'. Usa 'codex-sync help'.");
    return 1;
}

static int RunDoctor(SyncConfig config, SyncOrchestrator orchestrator)
{
    var home = config.ResolveCodexHomePath();
    var store = orchestrator.LoadLocalStore(config);
    var running = CodexProcessDetector.GetRunningProcesses();

    Console.WriteLine("CodexChatSync — Diagnóstico");
    Console.WriteLine($"  Directorio Codex : {home} ({(Directory.Exists(home) ? "OK" : "NO EXISTE")})");
    Console.WriteLine($"  session_index    : {(store.HasSessionIndex ? "OK" : "No encontrado")}");
    Console.WriteLine($"  state_5.sqlite   : {(store.HasStateDb ? "OK" : "No encontrado")}");
    Console.WriteLine($"  sqlite/codex.db  : {(store.HasCatalogDb ? "OK" : "No encontrado")}");
    Console.WriteLine($"  Proyectos        : {store.Projects.Count}");
    Console.WriteLine($"  Chats locales    : {store.Threads.Count} ({store.Threads.Sum(t => t.Segments.Count)} archivos rollout, {FormatBytes(store.Threads.Sum(t => t.TotalSizeBytes))})");
    Console.WriteLine($"  Codex en ejecución: {(running.Count == 0 ? "No (listo para importar)" : $"SÍ ({string.Join(", ", running)})")}");
    Console.WriteLine($"  GitHub repo      : {(config.GitHub.IsConfigured ? $"{config.GitHub.RepoFullName}@{config.GitHub.Branch}" : "No configurado")}");
    Console.WriteLine($"  Mapeos de ruta   : {config.PathMappings.Count}");
    Console.WriteLine($"  Config           : {ConfigStore.GetDefaultConfigPath()}");

    foreach (var w in store.Warnings)
        WriteWarn(w);

    return 0;
}

static int RunList(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    var includeArchived = !parsed.HasFlag("no-archived");
    var store = orchestrator.LoadLocalStore(config, includeArchived);
    var projectFilter = parsed.Get("project");
    var search = parsed.Get("search");

    var threads = store.Threads
        .Where(t => string.IsNullOrWhiteSpace(projectFilter) ||
                    string.Equals(t.DisplayProject, projectFilter, StringComparison.OrdinalIgnoreCase))
        .Where(t => string.IsNullOrWhiteSpace(search) ||
                    t.DisplayTitle.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    t.Cwd.Contains(search, StringComparison.OrdinalIgnoreCase) ||
                    t.Id.Contains(search, StringComparison.OrdinalIgnoreCase))
        .ToList();

    Console.WriteLine($"Chats encontrados: {threads.Count}");
    Console.WriteLine();
    Console.WriteLine($"{"ID",-38} {"PROYECTO",-16} {"SEG",3} {"TAMAÑO",9} {"ACTUALIZADO",-16} TÍTULO");
    Console.WriteLine(new string('-', 118));
    foreach (var t in threads)
    {
        var arch = t.Archived ? "[A] " : "";
        Console.WriteLine($"{t.Id,-38} {Trunc(t.DisplayProject, 16),-16} {t.Segments.Count,3} {FormatBytes(t.TotalSizeBytes),9} {t.UpdatedAtUtc.ToLocalTime():yyyy-MM-dd HH:mm} {arch}{Trunc(t.DisplayTitle, 40)}");
    }

    return 0;
}

static async Task<int> RunConfigAsync(SyncConfig config, CliArgs parsed)
{
    var sub = parsed.Positionals.FirstOrDefault()?.ToLowerInvariant() ?? "show";
    if (sub == "show")
    {
        Console.WriteLine($"Config file : {ConfigStore.GetDefaultConfigPath()}");
        Console.WriteLine($"Codex home  : {config.ResolveCodexHomePath()}");
        Console.WriteLine($"GitHub owner: {config.GitHub.Owner}");
        Console.WriteLine($"GitHub repo : {config.GitHub.Repo}");
        Console.WriteLine($"GitHub branch: {config.GitHub.Branch}");
        Console.WriteLine($"Base path   : {config.GitHub.BasePath}");
        Console.WriteLine($"Token       : {(string.IsNullOrWhiteSpace(config.GitHub.ProtectedToken) ? "(no configurado)" : "(guardado y cifrado)")}");
        Console.WriteLine($"Auto-backup : {config.AutoBackupBeforeImport}");
        Console.WriteLine($"Update codex.db: {config.UpdateLocalCatalogDb}");
        return 0;
    }

    if (sub == "github")
    {
        if (parsed.Get("owner") is { } owner) config.GitHub.Owner = owner;
        if (parsed.Get("repo") is { } repo) config.GitHub.Repo = repo;
        if (parsed.Get("branch") is { } branch) config.GitHub.Branch = branch;
        if (parsed.Get("base-path") is { } basePath) config.GitHub.BasePath = basePath;
        if (parsed.Get("api-url") is { } apiUrl) config.GitHub.ApiBaseUrl = apiUrl;
        if (parsed.Get("token") is { } token)
            config.GitHub.ProtectedToken = SecretProtector.Protect(token);
        else if (parsed.HasFlag("token-stdin"))
        {
            var stdinToken = (await Console.In.ReadLineAsync())?.Trim();
            if (!string.IsNullOrWhiteSpace(stdinToken))
                config.GitHub.ProtectedToken = SecretProtector.Protect(stdinToken);
        }

        ConfigStore.Save(config, parsed.Get("config"));
        Console.WriteLine("Configuración de GitHub guardada.");

        if (parsed.HasFlag("test") || config.GitHub.IsConfigured)
        {
            using var transport = new GitHubApiTransport(config.GitHub);
            var (ok, msg) = await transport.TestConnectionAsync();
            if (ok) Console.WriteLine($"OK: {msg}");
            else WriteError(msg);
            return ok ? 0 : 1;
        }
        return 0;
    }

    if (sub == "test")
    {
        using var transport = new GitHubApiTransport(config.GitHub);
        var (ok, msg) = await transport.TestConnectionAsync();
        if (ok) Console.WriteLine($"OK: {msg}");
        else WriteError(msg);
        return ok ? 0 : 1;
    }

    WriteError($"Subcomando desconocido de config: '{sub}'. Usa: show | github | test");
    return 1;
}

static int RunMap(SyncConfig config, CliArgs parsed)
{
    var sub = parsed.Positionals.FirstOrDefault()?.ToLowerInvariant() ?? "list";
    if (sub == "list")
    {
        if (config.PathMappings.Count == 0)
        {
            Console.WriteLine("No hay mapeos de ruta configurados.");
            return 0;
        }
        for (var i = 0; i < config.PathMappings.Count; i++)
        {
            var m = config.PathMappings[i];
            Console.WriteLine($"[{i}] {(m.Enabled ? "ON " : "OFF")} {m.SourcePrefix} => {m.TargetPrefix}");
        }
        return 0;
    }

    if (sub == "add")
    {
        var expr = parsed.Positionals.Skip(1).FirstOrDefault();
        if (string.IsNullOrWhiteSpace(expr))
        {
            WriteError("Usa: codex-sync map add \"C:\\Origen=C:\\Destino\"");
            return 1;
        }
        if (!PathMapping.TryParse(expr, out var mapping, out var err) || mapping is null)
        {
            WriteError(err ?? "Usa: codex-sync map add \"C:\\Origen=C:\\Destino\"");
            return 1;
        }
        config.PathMappings.Add(mapping);
        ConfigStore.Save(config, parsed.Get("config"));
        Console.WriteLine($"Mapeo agregado: {mapping.SourcePrefix} => {mapping.TargetPrefix}");
        return 0;
    }

    if (sub == "remove")
    {
        var idxStr = parsed.Positionals.Skip(1).FirstOrDefault();
        if (!int.TryParse(idxStr, out var idx) || idx < 0 || idx >= config.PathMappings.Count)
        {
            WriteError("Índice inválido. Usa 'codex-sync map list' para ver los índices.");
            return 1;
        }
        var removed = config.PathMappings[idx];
        config.PathMappings.RemoveAt(idx);
        ConfigStore.Save(config, parsed.Get("config"));
        Console.WriteLine($"Eliminado: {removed.SourcePrefix} => {removed.TargetPrefix}");
        return 0;
    }

    if (sub == "clear")
    {
        config.PathMappings.Clear();
        ConfigStore.Save(config, parsed.Get("config"));
        Console.WriteLine("Mapeos eliminados.");
        return 0;
    }

    WriteError($"Subcomando desconocido de map: '{sub}'. Usa: list | add | remove | clear");
    return 1;
}

static async Task<int> RunStatusAsync(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    if (!config.GitHub.IsConfigured)
    {
        WriteError("GitHub no está configurado. Ejecuta: codex-sync config github --owner <user> --repo <repo> --token <pat>");
        return 1;
    }

    var (_, remote, diff) = await orchestrator.GetGitHubStatusAsync(config);
    Console.WriteLine($"Repo remoto: {config.GitHub.RepoFullName}@{config.GitHub.Branch} ({remote.Threads.Count} chats)");
    Console.WriteLine();
    Console.WriteLine($"{"ESTADO",-20} {"ID",-38} {"PROYECTO",-16} {"TAMAÑO",9} TÍTULO");
    Console.WriteLine(new string('-', 118));
    foreach (var d in diff)
    {
        Console.WriteLine($"{d.StatusLabel,-20} {d.ThreadId,-38} {Trunc(d.DisplayProject, 16),-16} {FormatBytes(d.SizeBytes),9} {Trunc(d.DisplayTitle, 32)}");
    }

    Console.WriteLine();
    Console.WriteLine($"Resumen: {diff.Count(d => d.Status == SyncItemStatus.UpToDate)} sincronizados, " +
                      $"{diff.Count(d => d.Status == SyncItemStatus.LocalOnly)} solo local, " +
                      $"{diff.Count(d => d.Status == SyncItemStatus.LocalNewer)} local más reciente, " +
                      $"{diff.Count(d => d.Status == SyncItemStatus.RemoteOnly)} solo remoto, " +
                      $"{diff.Count(d => d.Status == SyncItemStatus.RemoteNewer)} remoto más reciente, " +
                      $"{diff.Count(d => d.Status == SyncItemStatus.Conflict)} divergencia.");
    return 0;
}

static async Task<int> RunSyncAsync(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    var ids = ParseIdSet(parsed.Get("ids"));
    var options = BuildImportOptions(config, parsed);
    var progress = new Progress<string>(msg => Console.WriteLine($"  -> {msg}"));
    var result = await orchestrator.SyncAsync(config, options, ids, progress: progress);
    return PrintResult(result);
}

static async Task<int> RunPushAsync(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    var ids = ParseIdSet(parsed.Get("ids"));
    var project = parsed.Get("project");
    var forceAll = parsed.HasFlag("all-force");
    var message = parsed.Get("message");
    var progress = new Progress<string>(msg => Console.WriteLine($"  -> {msg}"));

    var result = await orchestrator.PushToGitHubAsync(
        config,
        selectedThreadIds: ids,
        projectFilter: project,
        pushOnlyChanged: !forceAll,
        commitMessage: message,
        progress: progress);

    return PrintResult(result);
}

static async Task<int> RunPullAsync(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    var ids = ParseIdSet(parsed.Get("ids"));
    var project = parsed.Get("project");
    var options = BuildImportOptions(config, parsed);
    var progress = new Progress<string>(msg => Console.WriteLine($"  -> {msg}"));

    var result = await orchestrator.PullFromGitHubAsync(
        config,
        options,
        selectedThreadIds: ids,
        projectFilter: project,
        pullOnlyRemoteUpdates: !parsed.HasFlag("all-force"),
        progress: progress);

    return PrintResult(result);
}

static int RunExport(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    var output = parsed.Get("out") ?? parsed.Positionals.FirstOrDefault()
        ?? $"codex-chats-{DateTime.Now:yyyyMMdd-HHmmss}.zip";
    var ids = ParseIdSet(parsed.Get("ids"));
    var project = parsed.Get("project");
    var progress = new Progress<string>(msg => Console.WriteLine($"  -> {msg}"));

    var result = orchestrator.ExportToZip(config, output, ids, project, progress);
    return PrintResult(result);
}

static int RunExportMarkdown(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    var id = parsed.Positionals.FirstOrDefault() ?? parsed.Get("id");
    if (string.IsNullOrWhiteSpace(id))
    {
        WriteError("Debes indicar el ID del chat. Ej: codex-sync export-md <thread-id> --out chat.md");
        return 1;
    }

    var store = orchestrator.LoadLocalStore(config, includeArchived: true);
    var thread = store.Threads.FirstOrDefault(t => string.Equals(t.Id, id, StringComparison.OrdinalIgnoreCase));
    if (thread is null)
    {
        WriteError($"No se encontró ningún chat local con ID '{id}'.");
        return 1;
    }

    var output = parsed.Get("out") ?? $"{thread.Id}.md";
    ThreadMarkdownExporter.ExportToFile(thread, output);
    Console.WriteLine($"Exportado a Markdown: {Path.GetFullPath(output)}");
    return 0;
}

static int RunImport(SyncConfig config, SyncOrchestrator orchestrator, CliArgs parsed)
{
    var input = parsed.Get("in") ?? parsed.Positionals.FirstOrDefault();
    if (string.IsNullOrWhiteSpace(input))
    {
        WriteError("Debes indicar el archivo .zip a importar. Ej: codex-sync import chats.zip");
        return 1;
    }

    var ids = ParseIdSet(parsed.Get("ids"));
    var project = parsed.Get("project");
    var options = BuildImportOptions(config, parsed);
    var progress = new Progress<string>(msg => Console.WriteLine($"  -> {msg}"));

    var result = orchestrator.ImportFromZip(config, input, options, ids, project, progress);
    return PrintResult(result);
}

static async Task<int> RunUpdateAsync(SyncConfig config, CliArgs parsed)
{
    var sub = parsed.Positionals.FirstOrDefault()?.ToLowerInvariant() ?? "check";
    if (sub == "config")
    {
        if (parsed.Get("owner") is { } owner) config.Updates.Owner = owner;
        if (parsed.Get("repo") is { } repo) config.Updates.Repo = repo;
        if (parsed.HasFlag("disable-startup")) config.Updates.CheckOnStartup = false;
        if (parsed.HasFlag("enable-startup")) config.Updates.CheckOnStartup = true;
        ConfigStore.Save(config, parsed.Get("config"));
        Console.WriteLine($"Repositorio de actualizaciones guardado: {config.Updates.RepoFullName}");
        return 0;
    }

    var res = await AppUpdateService.CheckForUpdateAsync(config.Updates, config.GitHub.ProtectedToken);
    if (!res.Success)
    {
        WriteError(res.ErrorMessage ?? "No se pudo comprobar actualizaciones.");
        return 1;
    }

    Console.WriteLine($"Versión actual : v{res.CurrentVersion}");
    Console.WriteLine($"Última versión : v{res.LatestVersion} ({res.TagName})");
    if (res.UpdateAvailable)
    {
        Console.WriteLine($"¡Hay una actualización disponible! ({res.AssetName ?? res.HtmlUrl})");
        if (!string.IsNullOrWhiteSpace(res.HtmlUrl))
            Console.WriteLine($"Release: {res.HtmlUrl}");
    }
    else
    {
        Console.WriteLine("Ya tienes la última versión.");
    }
    return 0;
}

static int RunBackups(SyncConfig config)
{
    var backups = CodexBackupService.ListBackups(config.ResolveCodexHomePath());
    if (backups.Count == 0)
    {
        Console.WriteLine("No hay backups creados todavía.");
        return 0;
    }

    Console.WriteLine($"Backups en {CodexBackupService.GetBackupsRoot(config.ResolveCodexHomePath())}:");
    foreach (var b in backups)
        Console.WriteLine($"  {b.Id}  ({b.Files.Count} archivos, {FormatBytes(b.TotalSizeBytes)})");
    return 0;
}

static int RunRestore(SyncConfig config, CliArgs parsed)
{
    var id = parsed.Positionals.FirstOrDefault();
    if (string.IsNullOrWhiteSpace(id))
    {
        WriteError("Debes indicar el ID del backup. Usa 'codex-sync backups' para listarlos.");
        return 1;
    }

    CodexBackupService.RestoreBackup(config.ResolveCodexHomePath(), id, parsed.HasFlag("force"));
    Console.WriteLine($"Backup '{id}' restaurado correctamente.");
    return 0;
}

static ImportOptions BuildImportOptions(SyncConfig config, CliArgs parsed)
{
    var mappings = new List<PathMapping>(config.PathMappings);
    foreach (var expr in parsed.GetAll("map"))
    {
        if (PathMapping.TryParse(expr, out var m, out var err) && m is not null)
            mappings.Add(m);
        else
            throw new ArgumentException(err);
    }

    return new ImportOptions
    {
        DryRun = parsed.HasFlag("dry-run"),
        ForceWhenCodexRunning = parsed.HasFlag("force"),
        CreateBackup = config.AutoBackupBeforeImport && !parsed.HasFlag("no-backup"),
        MaxBackupsToKeep = config.MaxBackupsToKeep,
        UpdateStateDb = !parsed.HasFlag("no-state-db"),
        UpdateCatalogDb = config.UpdateLocalCatalogDb && !parsed.HasFlag("no-catalog-db"),
        OverwriteNewerLocal = parsed.HasFlag("overwrite"),
        PathMappings = mappings
    };
}

static int PrintResult(SyncOperationResult result)
{
    foreach (var msg in result.Messages)
        Console.WriteLine(msg);
    foreach (var warn in result.Warnings)
        WriteWarn(warn);
    foreach (var err in result.Errors)
        WriteError(err);

    Console.WriteLine();
    Console.WriteLine(result.Success
        ? $"Listo: {result.ProcessedCount} chat(s), {result.FilesUploaded} subido(s), {result.FilesDownloaded} descargado(s)/escritos, {result.SkippedCount} sin cambios."
        : "La operación terminó con errores.");
    return result.Success ? 0 : 1;
}

static HashSet<string>? ParseIdSet(string? csv)
{
    if (string.IsNullOrWhiteSpace(csv))
        return null;
    return csv.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);
}

static string FormatBytes(long bytes)
{
    if (bytes < 1024) return $"{bytes} B";
    if (bytes < 1024 * 1024) return $"{bytes / 1024.0:N1} KB";
    return $"{bytes / (1024.0 * 1024.0):N1} MB";
}

static string Trunc(string s, int max) =>
    s.Length <= max ? s : s[..(max - 1)] + "…";

static void WriteWarn(string msg)
{
    var old = Console.ForegroundColor;
    Console.ForegroundColor = ConsoleColor.Yellow;
    Console.WriteLine($"[AVISO] {msg}");
    Console.ForegroundColor = old;
}

static void WriteError(string msg)
{
    var old = Console.ForegroundColor;
    Console.ForegroundColor = ConsoleColor.Red;
    Console.Error.WriteLine($"[ERROR] {msg}");
    Console.ForegroundColor = old;
}

static void PrintHelp()
{
    Console.WriteLine("""
        CodexChatSync — Sincronizador de chats de Codex Desktop (GitHub API + ZIP portable)

        Uso:
          codex-sync doctor
          codex-sync list [--project <nombre>] [--search <texto>] [--no-archived]
          codex-sync config show
          codex-sync config github --owner <user> --repo <repo> [--branch main] [--base-path <ruta>] --token <pat> [--test]
          codex-sync config test
          codex-sync map list | add "C:\Origen=C:\Destino" | remove <idx> | clear
          codex-sync status
          codex-sync sync [--ids id1,id2] [--map "old=new"] [--dry-run] [--force]
          codex-sync push [--ids id1,id2] [--project <nombre>] [--message "msg"] [--all-force]
          codex-sync pull [--ids id1,id2] [--project <nombre>] [--map "old=new"] [--dry-run] [--overwrite] [--force]
          codex-sync export --out chats.zip [--ids id1,id2] [--project <nombre>]
          codex-sync export-md <thread-id> [--out chat.md]
          codex-sync import chats.zip [--ids id1,id2] [--project <nombre>] [--map "old=new"] [--dry-run] [--force]
          codex-sync backups
          codex-sync restore <backup-id> [--force]
          codex-sync update check | config --owner <user> --repo <repo>

        Opciones globales:
          --codex-home <ruta>   Ruta alternativa a %USERPROFILE%\.codex
          --config <ruta>       Ruta alternativa a config.json
        """);
}

static CliArgs ParseArgs(string[] rawArgs)
{
    var positionals = new List<string>();
    var options = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
    var flags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    for (var i = 0; i < rawArgs.Length; i++)
    {
        var token = rawArgs[i];
        if (token.StartsWith("--", StringComparison.Ordinal))
        {
            var key = token[2..];
            var eq = key.IndexOf('=');
            if (eq > 0)
            {
                AddOpt(options, key[..eq], key[(eq + 1)..]);
            }
            else if (i + 1 < rawArgs.Length && !rawArgs[i + 1].StartsWith("--", StringComparison.Ordinal))
            {
                AddOpt(options, key, rawArgs[++i]);
            }
            else
            {
                flags.Add(key);
            }
        }
        else
        {
            positionals.Add(token);
        }
    }

    return new CliArgs(positionals, options, flags);

    static void AddOpt(Dictionary<string, List<string>> map, string k, string v)
    {
        if (!map.TryGetValue(k, out var list))
            map[k] = list = [];
        list.Add(v);
    }
}

sealed record CliArgs(
    List<string> Positionals,
    Dictionary<string, List<string>> Options,
    HashSet<string> Flags)
{
    public string? Get(string key) => Options.TryGetValue(key, out var list) && list.Count > 0 ? list[^1] : null;
    public IReadOnlyList<string> GetAll(string key) => Options.TryGetValue(key, out var list) ? list : [];
    public bool HasFlag(string key) => Flags.Contains(key) || (Options.TryGetValue(key, out var l) && l.Count > 0 && bool.TryParse(l[^1], out var b) && b);
}
