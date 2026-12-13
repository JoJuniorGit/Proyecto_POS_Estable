# S1 regression probes for monitor-health.ps1: strict-loopback DetailsUrl + config DataDir ignored.
# Run: powershell.exe -NoProfile -ExecutionPolicy Bypass -File docs/monitor-health.loopback.Tests.ps1
param([string]$Scratch = (Join-Path $env:TEMP "mh-loopback-test"))
$script = Join-Path $PSScriptRoot "monitor-health.ps1"
New-Item -ItemType Directory -Force $Scratch | Out-Null
foreach ($case in @(@{Url="http://192.168.1.5:5001/x"; Ok=$false}, @{Url="https://evil.example.com/x"; Ok=$false},
                   @{Url="http://localhost.evil.com/x"; Ok=$false}, @{Url="http://localhost:5000/x"; Ok=$true},
                   @{Url="http://127.0.0.1:5000/x"; Ok=$true})) {
  $cfg = Join-Path $Scratch "c.json"
  @{HealthUrl="http://127.0.0.1:59999/health"; DetailsUrl=$case.Url; Token="t"; DataDir=(Join-Path $Scratch "evil")} |
    ConvertTo-Json | Set-Content $cfg -Encoding UTF8
  powershell.exe -NoProfile -ExecutionPolicy Bypass -File $script -ImportOnly -Config $cfg *> $null
  if (($LASTEXITCODE -eq 0) -ne $case.Ok) { throw "FAIL $($case.Url) exit=$LASTEXITCODE expectedOk=$($case.Ok)" }
}
. $script -ImportOnly -Config $cfg -DataDir (Join-Path $Scratch "cli")
if ($settings.DataDir -ne (Join-Path $Scratch "cli")) { throw "FAIL CLI DataDir not authoritative: $($settings.DataDir)" }
Write-Output "PASS S1 loopback + DataDir probes"
