#Requires -Version 7.0
<#
.SYNOPSIS
    Genera el par de claves ECDsa P-256 del updater o firma un paquete de actualizacion.

.DESCRIPTION
    Modo 1 (-GenerateKeyPair): crea una clave privada PKCS#8 fuera del repositorio y la
    clave publica SPKI que se embebe en UpdaterService/Keys/updater-public.pem.

    Modo 2 (-PackagePath ...): calcula el SHA-256 del .zip y escribe el manifiesto
    <paquete>.zip.sig.json firmado con ECDsa P-256 + SHA-256 sobre el payload canonico:
        v1\n{version}\n{fileName}\n{sha256}\n{issuedAtUtc}

    Usa System.Security.Cryptography.ECDsa de .NET; no requiere OpenSSL.
#>
[CmdletBinding(DefaultParameterSetName = 'Sign')]
param(
    [Parameter(Mandatory = $true, ParameterSetName = 'GenerateKeyPair')]
    [switch] $GenerateKeyPair,

    [Parameter(Mandatory = $true, ParameterSetName = 'GenerateKeyPair')]
    [Parameter(Mandatory = $true, ParameterSetName = 'Sign')]
    [string] $PrivateKeyPath,

    [Parameter(Mandatory = $true, ParameterSetName = 'GenerateKeyPair')]
    [string] $PublicKeyPath,

    [Parameter(Mandatory = $true, ParameterSetName = 'Sign')]
    [string] $PackagePath,

    [Parameter(Mandatory = $true, ParameterSetName = 'Sign')]
    [string] $Version
)

$ErrorActionPreference = 'Stop'

function Write-ParentDirectory {
    param([string] $Path)

    $directory = Split-Path -Parent $Path
    if ($directory -and -not (Test-Path -LiteralPath $directory)) {
        New-Item -ItemType Directory -Path $directory -Force | Out-Null
    }
}

if ($PSCmdlet.ParameterSetName -eq 'GenerateKeyPair') {
    $repoRoot = Split-Path -Parent $PSScriptRoot
    $privateFullPath = [System.IO.Path]::GetFullPath($PrivateKeyPath)
    $publicFullPath = [System.IO.Path]::GetFullPath($PublicKeyPath)
    $repoPrefix = $repoRoot.TrimEnd([System.IO.Path]::DirectorySeparatorChar) + [System.IO.Path]::DirectorySeparatorChar

    if ($privateFullPath.StartsWith($repoPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "La clave privada no puede generarse dentro del repositorio ('$repoRoot'). Use una ruta fuera del repo (offline o GitHub Secrets): $privateFullPath"
    }

    if (Test-Path -LiteralPath $privateFullPath) {
        throw "Ya existe una clave privada en '$privateFullPath'. No se sobrescribe: genere un par nuevo o firme con la clave existente."
    }

    Write-ParentDirectory -Path $privateFullPath
    Write-ParentDirectory -Path $publicFullPath

    $ecdsa = [System.Security.Cryptography.ECDsa]::Create(
        [System.Security.Cryptography.ECCurve+NamedCurves]::nistP256)
    try {
        [System.IO.File]::WriteAllText($privateFullPath, $ecdsa.ExportPkcs8PrivateKeyPem(), [System.Text.UTF8Encoding]::new($false))
        [System.IO.File]::WriteAllText($publicFullPath, $ecdsa.ExportSubjectPublicKeyInfoPem(), [System.Text.UTF8Encoding]::new($false))
    }
    finally {
        $ecdsa.Dispose()
    }

    Write-Host "Par ECDsa P-256 generado correctamente." -ForegroundColor Green
    Write-Host "  Clave privada (PKCS#8): $privateFullPath"
    Write-Host "  Clave publica (SPKI):   $publicFullPath"
    Write-Warning "CUSTODIA OBLIGATORIA: la clave privada NUNCA debe entrar al repositorio. Guardela offline o en GitHub Secrets y use '$publicFullPath' para embeberla en UpdaterService/Keys/updater-public.pem."
    exit 0
}

$packageFullPath = [System.IO.Path]::GetFullPath($PackagePath)
$privateFullPath = [System.IO.Path]::GetFullPath($PrivateKeyPath)

if (-not (Test-Path -LiteralPath $packageFullPath -PathType Leaf)) {
    throw "No existe el paquete a firmar: $packageFullPath"
}

if (-not (Test-Path -LiteralPath $privateFullPath -PathType Leaf)) {
    throw "No existe la clave privada: $privateFullPath"
}

if ([string]::IsNullOrWhiteSpace($Version)) {
    throw "Version es obligatoria y no puede estar vacia."
}

if ($Version -match "[\r\n]") {
    throw "Version no puede contener saltos de linea: romperia el payload canonico."
}

$fileName = [System.IO.Path]::GetFileName($packageFullPath)
if ([string]::IsNullOrWhiteSpace($fileName)) {
    throw "No se pudo obtener el nombre de archivo del paquete: $packageFullPath"
}

$sha256 = (Get-FileHash -LiteralPath $packageFullPath -Algorithm SHA256).Hash
if ($sha256 -notmatch '^[0-9A-F]{64}$') {
    throw "SHA-256 inesperado para '$packageFullPath': '$sha256'."
}

$issuedAtUtc = [DateTimeOffset]::UtcNow.ToString('O', [System.Globalization.CultureInfo]::InvariantCulture)
$canonicalPayload = @('v1', $Version, $fileName, $sha256, $issuedAtUtc) -join "`n"

$ecdsa = [System.Security.Cryptography.ECDsa]::Create()
try {
    $ecdsa.ImportFromPem([System.IO.File]::ReadAllText($privateFullPath))
    if ($ecdsa.KeySize -ne 256) {
        throw "La clave privada no es ECDsa P-256 (KeySize=$($ecdsa.KeySize))."
    }

    $signature = $ecdsa.SignData(
        [System.Text.Encoding]::UTF8.GetBytes($canonicalPayload),
        [System.Security.Cryptography.HashAlgorithmName]::SHA256)
}
finally {
    $ecdsa.Dispose()
}

$manifest = [ordered]@{
    version         = $Version
    fileName        = $fileName
    sha256          = $sha256
    issuedAtUtc     = $issuedAtUtc
    signatureBase64 = [System.Convert]::ToBase64String($signature)
}

$manifestPath = "$packageFullPath.sig.json"
$manifestJson = $manifest | ConvertTo-Json -Depth 8
[System.IO.File]::WriteAllText(
    $manifestPath,
    $manifestJson + [System.Environment]::NewLine,
    [System.Text.UTF8Encoding]::new($false))

Write-Host "Manifiesto firmado correctamente: $manifestPath" -ForegroundColor Green
Write-Host "  version: $Version"
Write-Host "  sha256:  $sha256"
Write-Host "  emitido: $issuedAtUtc"
exit 0
