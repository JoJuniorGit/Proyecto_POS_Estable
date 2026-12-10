<#
.SYNOPSIS
    Regenera las capturas de modales/submodales de Desktop.Client (WPF).

.DESCRIPTION
    Compila la herramienta tools/WpfModalGallery y la ejecuta en modo --e2e para renderizar
    cada modal real fuera de pantalla. La salida por defecto es artifacts/wpf-modales.

.EXAMPLE
    pwsh scripts/Capture-WpfModals.ps1

.EXAMPLE
    pwsh scripts/Capture-WpfModals.ps1 -Filter checkout

.EXAMPLE
    pwsh scripts/Capture-WpfModals.ps1 -Output artifacts/wpf-modales-v2 -MaxCaptures 10
#>
[CmdletBinding()]
param(
    [string]$Output = "artifacts/wpf-modales",
    [string]$Filter = "",
    [ValidateRange(0, 1000)]
    [int]$MaxCaptures = 0,
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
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

dotnet build $project -c $Configuration --nologo

$arguments = @($outputPath)
if (-not [string]::IsNullOrWhiteSpace($Filter)) {
    $arguments += $Filter
}

if ($MaxCaptures -gt 0) {
    $arguments += $MaxCaptures.ToString()
}

dotnet run --project $project -c $Configuration --no-build -- @arguments

$pngCount = @(Get-ChildItem -LiteralPath $outputPath -File -Filter *.png -ErrorAction SilentlyContinue).Count
Write-Host "Capturas generadas: $pngCount en $outputPath"
