<#
.SYNOPSIS
    Captura todas las secciones y subsecciones del cliente web (React POS).

.DESCRIPTION
    Ejecuta Playwright sobre la app real con los fixtures dev de la galería (`/?mock-api=1`).
    Cada archivo es una captura full-page; las subsecciones con tabs generan un archivo por tab.
    Salida por defecto: artifacts/vistas-web.

.EXAMPLE
    pwsh scripts/Capture-WebViews.ps1

.EXAMPLE
    pwsh scripts/Capture-WebViews.ps1 -Filter settings,credit

.EXAMPLE
    pwsh scripts/Capture-WebViews.ps1 -Output artifacts/vistas-web-v2 -KeepOutput

.EXAMPLE
    pwsh scripts/Capture-WebViews.ps1 -Theme dark -Output artifacts/vistas-web/dark -KeepOutput
#>
[CmdletBinding()]
param(
    [string]$Output = "artifacts/vistas-web",
    [string]$Filter = "",
    [ValidateSet('light', 'dark')]
    [string]$Theme = "light",
    [switch]$KeepOutput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$frontend = Join-Path $repoRoot "Web.Frontend"
$spec = "e2e/views.capture.spec.js"

if (-not (Test-Path -LiteralPath (Join-Path $frontend $spec))) {
    throw "No se encontró el spec de captura de vistas: $spec"
}

$outputPath = if ([System.IO.Path]::IsPathRooted($Output)) {
    $Output
} else {
    Join-Path $repoRoot $Output
}

$env:CAPTURE_WEB_VIEWS = '1'
$env:VIEWS_OUTPUT = $outputPath
$env:VIEWS_FILTER = $Filter
$env:VIEWS_THEME = $Theme
if ($KeepOutput) {
    $env:VIEWS_KEEP = '1'
} else {
    Remove-Item Env:\VIEWS_KEEP -ErrorAction SilentlyContinue
}

Push-Location $frontend
try {
    npx playwright test $spec --project=chromium
}
finally {
    Pop-Location
}

$pngCount = @(Get-ChildItem -LiteralPath $outputPath -File -Filter *.png -ErrorAction SilentlyContinue).Count
Write-Host "Capturas generadas: $pngCount en $outputPath"
