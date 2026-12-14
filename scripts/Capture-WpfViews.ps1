<#
.SYNOPSIS
    Captura todas las secciones y subsecciones de Desktop.Client (WPF).

.DESCRIPTION
    Compila tools/WpfModalGallery y lo ejecuta con --views: renderiza cada vista real fuera de
    pantalla, a 1366 DIP de ancho y alto automático, con el modo mock --e2e (sin backend ni
    PostgreSQL). Genera un PNG por sección/tab y un README con el índice.
    Salida por defecto: artifacts/vistas-wpf.

.EXAMPLE
    pwsh scripts/Capture-WpfViews.ps1

.EXAMPLE
    pwsh scripts/Capture-WpfViews.ps1 -Filter configuracion

.EXAMPLE
    pwsh scripts/Capture-WpfViews.ps1 -Output artifacts/vistas-wpf-v2 -MaxCaptures 10

.EXAMPLE
    pwsh scripts/Capture-WpfViews.ps1 -KeepOutput
#>
[CmdletBinding()]
param(
    [string]$Output = "artifacts/vistas-wpf",
    [string]$Filter = "",
    [ValidateRange(0, 1000)]
    [int]$MaxCaptures = 0,
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release",
    [switch]$KeepOutput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repoRoot "tools/WpfModalGallery/WpfModalGallery.csproj"
$outputPath = if ([System.IO.Path]::IsPathRooted($Output)) {
    $Output
} else {
    Join-Path $repoRoot $Output
}

if (-not (Test-Path -LiteralPath $project)) {
    throw "No se encontró el proyecto del harness: $project"
}

if (-not $KeepOutput -and (Test-Path -LiteralPath $outputPath)) {
    Remove-Item -LiteralPath $outputPath -Recurse -Force
}

dotnet build $project -c $Configuration --nologo

$arguments = @($outputPath, $Filter)
if ($MaxCaptures -gt 0) {
    $arguments += $MaxCaptures.ToString()
}

$arguments += '--views'

dotnet run --project $project -c $Configuration --no-build -- @arguments

$pngCount = @(Get-ChildItem -LiteralPath $outputPath -File -Filter *.png -ErrorAction SilentlyContinue).Count
Write-Host "Capturas generadas: $pngCount en $outputPath"
