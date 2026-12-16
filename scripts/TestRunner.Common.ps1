# Shared process-tree watchdog and helper functions for Run-FocusedTests.ps1 and
# Run-DotNetTestsBatched.ps1. Dot-source this file via $PSScriptRoot.

function Resolve-ProjectPath {
    param(
        [string]$InputPath,
        [string]$Label = "Test project",
        [switch]$RequireFile,
        [string]$EmptyPathMessage = ""
    )

    if ([string]::IsNullOrWhiteSpace($InputPath)) {
        if (-not [string]::IsNullOrWhiteSpace($EmptyPathMessage)) {
            throw $EmptyPathMessage
        }
        throw "$Label path cannot be empty."
    }

    $pathType = if ($RequireFile) { 'Leaf' } else { 'Any' }
    if (Test-Path -LiteralPath $InputPath -PathType $pathType) {
        return (Resolve-Path -LiteralPath $InputPath).Path
    }

    $repoRoot = Split-Path -Parent $PSScriptRoot
    $candidate = Join-Path $repoRoot $InputPath
    if (Test-Path -LiteralPath $candidate -PathType $pathType) {
        return (Resolve-Path -LiteralPath $candidate).Path
    }

    throw "$Label not found at '$InputPath' or '$candidate'."
}

function Test-IsWindowsPlatform {
    return ([System.Environment]::OSVersion.Platform -eq [System.PlatformID]::Win32NT) -or ($env:OS -eq 'Windows_NT')
}

function Ensure-ProcessStreamCollector {
    if ('CcProcessStreamCollector' -as [type]) {
        return
    }

    $source = @'
using System;
using System.Diagnostics;
using System.Text;
using System.Threading;

public sealed class CcProcessStreamCollector : IDisposable
{
    private readonly object _sync = new object();
    private readonly StringBuilder _stdout = new StringBuilder();
    private readonly StringBuilder _stderr = new StringBuilder();
    private readonly ManualResetEvent _outDone = new ManualResetEvent(false);
    private readonly ManualResetEvent _errDone = new ManualResetEvent(false);
    private readonly bool _echoToConsole;

    public CcProcessStreamCollector(bool echoToConsole)
    {
        _echoToConsole = echoToConsole;
    }

    public void Attach(Process process)
    {
        process.OutputDataReceived += HandleOutput;
        process.ErrorDataReceived += HandleError;
    }

    private void HandleOutput(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null)
        {
            _outDone.Set();
            return;
        }
        lock (_sync)
        {
            _stdout.AppendLine(e.Data);
            if (_echoToConsole)
            {
                Console.Out.WriteLine(e.Data);
            }
        }
    }

    private void HandleError(object sender, DataReceivedEventArgs e)
    {
        if (e.Data == null)
        {
            _errDone.Set();
            return;
        }
        lock (_sync)
        {
            _stderr.AppendLine(e.Data);
            if (_echoToConsole)
            {
                Console.Error.WriteLine(e.Data);
            }
        }
    }

    public void WaitForDrain(int timeoutMs)
    {
        _outDone.WaitOne(timeoutMs);
        _errDone.WaitOne(timeoutMs);
    }

    public string GetStdout()
    {
        lock (_sync)
        {
            return _stdout.ToString();
        }
    }

    public string GetStderr()
    {
        lock (_sync)
        {
            return _stderr.ToString();
        }
    }

    public void Dispose()
    {
        _outDone.Dispose();
        _errDone.Dispose();
    }
}
'@
    Add-Type -TypeDefinition $source -Language CSharp
}

function Join-ProcessArguments {
    param([string[]]$ArgumentList)

    $quoted = New-Object 'System.Collections.Generic.List[string]'
    foreach ($arg in $ArgumentList) {
        if ($null -eq $arg -or $arg.Length -eq 0) {
            $quoted.Add('""')
            continue
        }
        if ($arg -notmatch '[\s"&|<>()^%]') {
            $quoted.Add($arg)
            continue
        }
        $escaped = [regex]::Replace($arg, '(\\*)"', '$1$1\"')
        $escaped = [regex]::Replace($escaped, '(\\+)$', '$1$1')
        $quoted.Add('"' + $escaped + '"')
    }

    return [string]::Join(' ', $quoted)
}

function Stop-ProcessTree {
    param([System.Diagnostics.Process]$Process)

    if ($null -eq $Process) {
        return
    }

    try {
        if ($Process.HasExited) {
            return
        }
    }
    catch {
        return
    }

    if (Test-IsWindowsPlatform) {
        $prevErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & taskkill /PID $($Process.Id) /T /F 2>&1 | Out-Null
        }
        finally {
            $ErrorActionPreference = $prevErrorAction
        }
    }
    else {
        try {
            $Process.Kill($true)
        }
        catch {
            try { $Process.Kill() } catch { }
        }
    }
}

function Invoke-ProcessTreeWithTimeout {
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$ArgumentList,
        [Parameter(Mandatory = $true)][int]$TimeoutSeconds,
        [string]$WorkingDirectory = '',
        [bool]$StreamLive = $true
    )

    Ensure-ProcessStreamCollector

    $psi = New-Object System.Diagnostics.ProcessStartInfo
    $psi.FileName = $FilePath
    $psi.Arguments = Join-ProcessArguments -ArgumentList $ArgumentList
    $psi.UseShellExecute = $false
    $psi.RedirectStandardOutput = $true
    $psi.RedirectStandardError = $true
    $psi.CreateNoWindow = $true
    if (-not [string]::IsNullOrWhiteSpace($WorkingDirectory)) {
        $psi.WorkingDirectory = $WorkingDirectory
    }

    $proc = New-Object System.Diagnostics.Process
    $proc.StartInfo = $psi
    $collector = New-Object CcProcessStreamCollector ($StreamLive)
    $collector.Attach($proc)

    $timedOut = $false
    $exitCode = 1
    $procId = 0

    try {
        if (-not $proc.Start()) {
            throw "Failed to start process '$FilePath'."
        }
        $procId = $proc.Id
        $proc.BeginOutputReadLine()
        $proc.BeginErrorReadLine()

        $timeoutMs = $TimeoutSeconds * 1000
        $exited = $proc.WaitForExit($timeoutMs)
        if (-not $exited) {
            $timedOut = $true
            Stop-ProcessTree -Process $proc
            try { [void]$proc.WaitForExit(3000) } catch { }
            $collector.WaitForDrain(2000)
            $exitCode = 124
        }
        else {
            $collector.WaitForDrain(5000)
            try { [void]$proc.WaitForExit(1000) } catch { }
            $exitCode = $proc.ExitCode
        }

        return [PSCustomObject]@{
            ExitCode  = $exitCode
            TimedOut  = $timedOut
            Stdout    = $collector.GetStdout()
            Stderr    = $collector.GetStderr()
            ProcessId = $procId
        }
    }
    finally {
        if ($null -ne $collector) {
            $collector.Dispose()
        }
        if ($null -ne $proc) {
            $proc.Dispose()
        }
    }
}

function Get-HangingTestsFromSequenceXml {
    param([string]$ResultsDir)

    $found = New-Object 'System.Collections.Generic.List[string]'
    $seen = New-Object 'System.Collections.Generic.HashSet[string]' ([System.StringComparer]::Ordinal)

    if ([string]::IsNullOrWhiteSpace($ResultsDir) -or -not (Test-Path -LiteralPath $ResultsDir)) {
        return $found.ToArray()
    }

    $seqFiles = @(Get-ChildItem -LiteralPath $ResultsDir -Filter 'Sequence_*.xml' -Recurse -File -ErrorAction SilentlyContinue)
    foreach ($seqFile in $seqFiles) {
        $rawXml = Get-Content -LiteralPath $seqFile.FullName -Raw -Encoding UTF8 -ErrorAction SilentlyContinue
        if ([string]::IsNullOrWhiteSpace($rawXml)) {
            continue
        }

        $addedFromFile = $false
        try {
            $xmlDoc = New-Object System.Xml.XmlDocument
            $xmlDoc.LoadXml($rawXml)
            $testNodes = $xmlDoc.GetElementsByTagName('Test')
            if ($null -ne $testNodes -and $testNodes.Count -gt 0) {
                $incomplete = New-Object 'System.Collections.Generic.List[string]'
                $lastName = ''
                foreach ($node in $testNodes) {
                    $nameAttr = $node.GetAttribute('FullyQualifiedName')
                    if ([string]::IsNullOrWhiteSpace($nameAttr)) {
                        $nameAttr = $node.GetAttribute('Name')
                    }
                    if (-not [string]::IsNullOrWhiteSpace($nameAttr)) {
                        $lastName = $nameAttr.Trim()
                        if ($node.GetAttribute('Completed') -ieq 'False') {
                            $incomplete.Add($lastName)
                        }
                    }
                }

                if ($incomplete.Count -gt 0) {
                    foreach ($item in $incomplete) {
                        if ($seen.Add($item)) {
                            $found.Add($item)
                        }
                    }
                    $addedFromFile = $true
                }
                elseif (-not [string]::IsNullOrWhiteSpace($lastName)) {
                    if ($seen.Add($lastName)) {
                        $found.Add($lastName)
                    }
                    $addedFromFile = $true
                }
            }
        }
        catch {
            $addedFromFile = $false
        }

        if (-not $addedFromFile) {
            $regexMatches = [regex]::Matches($rawXml, '<Test\b[^>]*?(?:FullyQualifiedName|Name)\s*=\s*"([^"]+)"')
            if ($regexMatches.Count -gt 0) {
                $lastMatch = $regexMatches[$regexMatches.Count - 1].Groups[1].Value.Trim()
                if (-not [string]::IsNullOrWhiteSpace($lastMatch) -and $seen.Add($lastMatch)) {
                    $found.Add($lastMatch)
                }
            }
        }
    }

    return $found.ToArray()
}
