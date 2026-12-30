param(
    [ValidateSet("win-x64", "linux-x64", "all")]
    [string]$Runtime = "all"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$outRoot = Join-Path $root "publish"

$targets = if ($Runtime -eq "all") { @("win-x64", "linux-x64") } else { @($Runtime) }

foreach ($rid in $targets) {
    Write-Host "=== Publishing GUI ($rid) ===" -ForegroundColor Cyan
    dotnet publish (Join-Path $root "src\CodexChatSync.App\CodexChatSync.App.csproj") `
        -c Release `
        -r $rid `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -o (Join-Path $outRoot "$rid\gui")

    Write-Host "=== Publishing CLI ($rid) ===" -ForegroundColor Cyan
    dotnet publish (Join-Path $root "src\CodexChatSync.Cli\CodexChatSync.Cli.csproj") `
        -c Release `
        -r $rid `
        --self-contained true `
        -p:PublishSingleFile=true `
        -p:IncludeNativeLibrariesForSelfExtract=true `
        -o (Join-Path $outRoot "$rid\cli")
}

Write-Host "Done! Artifacts in: $outRoot" -ForegroundColor Green
