using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using CodexChatSync.Core.Models;
using CodexChatSync.Core.Security;

namespace CodexChatSync.Core.Sync;

public sealed record UpdateCheckResult
{
    public bool Success { get; init; }
    public bool UpdateAvailable { get; init; }
    public required Version CurrentVersion { get; init; }
    public Version? LatestVersion { get; init; }
    public string TagName { get; init; } = string.Empty;
    public string ReleaseName { get; init; } = string.Empty;
    public string ReleaseNotes { get; init; } = string.Empty;
    public string HtmlUrl { get; init; } = string.Empty;
    public string? AssetName { get; init; }
    public string? AssetDownloadUrl { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Checks GitHub Releases for newer versions of CodexChatSync, downloads the matching
/// platform archive (win-x64.zip / linux-x64.tar.gz), and launches a safe self-updating
/// helper script after the application exits.
/// </summary>
public static class AppUpdateService
{
    public static Version GetCurrentVersion(Assembly? assembly = null)
    {
        var asm = assembly ?? Assembly.GetEntryAssembly() ?? typeof(AppUpdateService).Assembly;
        var ver = asm.GetName().Version;
        if (ver is null)
            return new Version(1, 0, 0);
        return new Version(ver.Major, ver.Minor, Math.Max(0, ver.Build));
    }

    public static string GetCurrentRid()
    {
        var arch = RuntimeInformation.OSArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            _ => "x64"
        };

        if (OperatingSystem.IsWindows()) return $"win-{arch}";
        if (OperatingSystem.IsLinux()) return $"linux-{arch}";
        if (OperatingSystem.IsMacOS()) return $"osx-{arch}";
        return $"linux-{arch}";
    }

    public static bool TryParseVersionTag(string? tag, out Version? version)
    {
        version = null;
        if (string.IsNullOrWhiteSpace(tag))
            return false;

        var clean = tag.Trim().TrimStart('v', 'V');
        var dashIdx = clean.IndexOf('-');
        if (dashIdx > 0) clean = clean[..dashIdx];
        var plusIdx = clean.IndexOf('+');
        if (plusIdx > 0) clean = clean[..plusIdx];

        if (!Version.TryParse(clean, out var parsed))
            return false;

        version = new Version(parsed.Major, parsed.Minor, Math.Max(0, parsed.Build));
        return true;
    }

    public static async Task<UpdateCheckResult> CheckForUpdateAsync(
        AppUpdateSettings settings,
        string? protectedToken = null,
        Version? currentVersionOverride = null,
        string? ridOverride = null,
        HttpClient? httpClient = null,
        CancellationToken ct = default)
    {
        var current = currentVersionOverride ?? GetCurrentVersion();
        if (!settings.IsConfigured)
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = current,
                ErrorMessage = "Repositorio de actualizaciones no configurado."
            };
        }

        var ownsClient = httpClient is null;
        var http = httpClient ?? new HttpClient();
        try
        {
            if (http.BaseAddress is null)
                http.BaseAddress = new Uri(settings.ApiBaseUrl.TrimEnd('/') + "/");

            http.DefaultRequestHeaders.UserAgent.Clear();
            http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CodexChatSync", current.ToString()));
            http.DefaultRequestHeaders.Accept.Clear();
            http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            var token = SecretProtector.Unprotect(protectedToken);
            if (string.IsNullOrWhiteSpace(token))
                token = Environment.GetEnvironmentVariable("CODEX_SYNC_GITHUB_TOKEN") ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(token))
                http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

            using var resp = await http.GetAsync($"repos/{settings.Owner}/{settings.Repo}/releases/latest", ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                return new UpdateCheckResult
                {
                    Success = true,
                    UpdateAvailable = false,
                    CurrentVersion = current,
                    ErrorMessage = "No hay releases publicados aún."
                };
            }

            if (!resp.IsSuccessStatusCode)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    ErrorMessage = $"GitHub respondió {(int)resp.StatusCode} al consultar releases."
                };
            }

            var json = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? string.Empty : string.Empty;
            var name = root.TryGetProperty("name", out var n) ? n.GetString() ?? tag : tag;
            var notes = root.TryGetProperty("body", out var b) ? b.GetString() ?? string.Empty : string.Empty;
            var htmlUrl = root.TryGetProperty("html_url", out var h) ? h.GetString() ?? string.Empty : string.Empty;

            if (!TryParseVersionTag(tag, out var latest) || latest is null)
            {
                return new UpdateCheckResult
                {
                    Success = false,
                    CurrentVersion = current,
                    TagName = tag,
                    HtmlUrl = htmlUrl,
                    ErrorMessage = $"Tag de versión no reconocido: '{tag}'."
                };
            }

            var rid = ridOverride ?? GetCurrentRid();
            string? assetName = null;
            string? assetUrl = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var a in assets.EnumerateArray())
                {
                    var an = a.TryGetProperty("name", out var anp) ? anp.GetString() ?? string.Empty : string.Empty;
                    var au = a.TryGetProperty("browser_download_url", out var aup) ? aup.GetString() : null;
                    if (an.Contains(rid, StringComparison.OrdinalIgnoreCase) &&
                        (an.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                         an.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase)))
                    {
                        assetName = an;
                        assetUrl = au;
                        break;
                    }
                }
            }

            return new UpdateCheckResult
            {
                Success = true,
                UpdateAvailable = latest > current,
                CurrentVersion = current,
                LatestVersion = latest,
                TagName = tag,
                ReleaseName = name,
                ReleaseNotes = notes,
                HtmlUrl = htmlUrl,
                AssetName = assetName,
                AssetDownloadUrl = assetUrl
            };
        }
        catch (Exception ex)
        {
            return new UpdateCheckResult
            {
                Success = false,
                CurrentVersion = current,
                ErrorMessage = $"Error al buscar actualizaciones: {ex.Message}"
            };
        }
        finally
        {
            if (ownsClient)
                http.Dispose();
        }
    }

    public static async Task<string> DownloadAndExtractUpdateAsync(
        UpdateCheckResult update,
        string? protectedToken = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(update.AssetDownloadUrl) || string.IsNullOrWhiteSpace(update.AssetName))
            throw new InvalidOperationException("Este release no contiene un paquete compatible con tu sistema operativo.");

        var stageRoot = Path.Combine(
            Path.GetTempPath(),
            $"CodexChatSync-update-{update.LatestVersion}-{Guid.NewGuid():N}"[..40]);
        Directory.CreateDirectory(stageRoot);

        var archivePath = Path.Combine(stageRoot, update.AssetName);
        var extractDir = Path.Combine(stageRoot, "extracted");
        Directory.CreateDirectory(extractDir);

        using var http = new HttpClient();
        http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("CodexChatSync", update.CurrentVersion.ToString()));
        var token = SecretProtector.Unprotect(protectedToken);
        if (string.IsNullOrWhiteSpace(token))
            token = Environment.GetEnvironmentVariable("CODEX_SYNC_GITHUB_TOKEN") ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(token))
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        progress?.Report($"Descargando {update.AssetName}...");
        await using (var src = await http.GetStreamAsync(update.AssetDownloadUrl, ct))
        await using (var dst = File.Create(archivePath))
        {
            await src.CopyToAsync(dst, ct);
        }

        progress?.Report("Extrayendo actualización...");
        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            ZipFile.ExtractToDirectory(archivePath, extractDir, overwriteFiles: true);
        }
        else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            var psi = new ProcessStartInfo("tar") { UseShellExecute = false, RedirectStandardError = true };
            psi.ArgumentList.Add("-xzf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(extractDir);
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("No se pudo ejecutar 'tar' para extraer la actualización.");
            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0)
                throw new InvalidOperationException($"Error extrayendo tar.gz: {await proc.StandardError.ReadToEndAsync(ct)}");
        }
        else
        {
            throw new NotSupportedException($"Formato de paquete no soportado: {update.AssetName}");
        }

        var guiDir = Path.Combine(extractDir, "gui");
        return Directory.Exists(guiDir) ? guiDir : extractDir;
    }

    public static void LaunchUpdaterAndRestart(string stagedGuiDir, string currentAppDir, string executablePath)
    {
        var pid = Environment.ProcessId;
        var scriptDir = Path.GetDirectoryName(stagedGuiDir) ?? Path.GetTempPath();

        if (OperatingSystem.IsWindows())
        {
            var scriptPath = Path.Combine(scriptDir, "apply-update.ps1");
            var ps = $$"""
                $pidToWait = {{pid}}
                while (Get-Process -Id $pidToWait -ErrorAction SilentlyContinue) {
                    Start-Sleep -Milliseconds 250
                }
                Copy-Item -Path "{{stagedGuiDir}}\*" -Destination "{{currentAppDir}}" -Recurse -Force
                Start-Process -FilePath "{{executablePath}}"
                Start-Sleep -Seconds 2
                Remove-Item -Path "{{scriptDir}}" -Recurse -Force -ErrorAction SilentlyContinue
                """;
            File.WriteAllText(scriptPath, ps, Encoding.UTF8);

            var psi = new ProcessStartInfo("powershell.exe")
            {
                UseShellExecute = false,
                CreateNoWindow = true
            };
            psi.ArgumentList.Add("-NoProfile");
            psi.ArgumentList.Add("-ExecutionPolicy");
            psi.ArgumentList.Add("Bypass");
            psi.ArgumentList.Add("-File");
            psi.ArgumentList.Add(scriptPath);
            Process.Start(psi);
            return;
        }

        var shPath = Path.Combine(scriptDir, "apply-update.sh");
        var sh = $"""
            #!/usr/bin/env sh
            while kill -0 {pid} 2>/dev/null; do sleep 0.25; done
            cp -rf "{stagedGuiDir}/." "{currentAppDir}/"
            chmod +x "{executablePath}" 2>/dev/null || true
            nohup "{executablePath}" >/dev/null 2>&1 &
            sleep 2
            rm -rf "{scriptDir}" >/dev/null 2>&1 || true
            """;
        File.WriteAllText(shPath, sh, Encoding.UTF8);
        File.SetUnixFileMode(shPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        Process.Start(new ProcessStartInfo("sh", shPath) { UseShellExecute = false });
    }
}
