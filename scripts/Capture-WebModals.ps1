<#
.SYNOPSIS
    Regenera las capturas de modales web (React POS).

.DESCRIPTION
    Ejecuta la galería dev con Playwright, API mockeada y tema oscuro.
    Salida por defecto: artifacts/web-modales.

.EXAMPLE
    pwsh scripts/Capture-WebModals.ps1

.EXAMPLE
    pwsh scripts/Capture-WebModals.ps1 -Filter credit

.EXAMPLE
    pwsh scripts/Capture-WebModals.ps1 -Output artifacts/web-modales-v2 -KeepOutput
#>
[CmdletBinding()]
param(
    [string]$Output = "artifacts/web-modales",
    [string]$Filter = "",
    [switch]$KeepOutput
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Split-Path -Parent $PSScriptRoot
$frontend = Join-Path $repoRoot "Web.Frontend"
$spec = "e2e/modal-gallery.capture.spec.js"

if (-not (Test-Path -LiteralPath (Join-Path $frontend $spec))) {
    throw "No se encontró el spec de la galería: $spec"
}

$outputPath = if ([System.IO.Path]::IsPathRooted($Output)) {
    $Output
} else {
    Join-Path $repoRoot $Output
}

$env:CAPTURE_WEB_MODALS = '1'
$env:MODAL_GALLERY_OUTPUT = $outputPath
$env:MODAL_GALLERY_FILTER = $Filter
if ($KeepOutput) {
    $env:MODAL_GALLERY_KEEP = '1'
} else {
    Remove-Item Env:\MODAL_GALLERY_KEEP -ErrorAction SilentlyContinue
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
