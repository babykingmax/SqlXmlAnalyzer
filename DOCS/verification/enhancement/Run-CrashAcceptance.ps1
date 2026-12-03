#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [switch]$FunctionsOnly)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
$run = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + $Configuration
$privateRoot = Join-Path $env:LOCALAPPDATA "SqlXmlAnalyzer/reliability-acceptance/$run"
$summaryRoot = Join-Path $PSScriptRoot "G1/$run"
[void][IO.Directory]::CreateDirectory($summaryRoot)
$hostDll = Join-Path $repository "src/SqlXmlAnalyzer.CrashHost/bin/$Configuration/net8.0/SqlXmlAnalyzer.CrashHost.dll"
$probeDll = Join-Path $repository "src/SqlXmlAnalyzer.CrashProbe/bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.CrashProbe.dll"
$debugger = (Get-Command cdb.exe -ErrorAction Stop).Source
. (Join-Path $PSScriptRoot 'ReliabilityEvidence.ps1')
$evidenceBinding = Get-ReliabilityBinding $Configuration

function Start-Captured([string]$Executable, [string[]]$Arguments) {
    $info = [Diagnostics.ProcessStartInfo]::new($Executable)
    $info.WorkingDirectory = $repository
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    foreach ($arg in $Arguments) { $info.ArgumentList.Add($arg) }
    $process = [Diagnostics.Process]::Start($info)
    return @{ process=$process; stdout=$process.StandardOutput.ReadToEndAsync(); stderr=$process.StandardError.ReadToEndAsync() }
}
function Finish-Captured($Child, [string]$Prefix, [int]$TimeoutSeconds = 45) {
    $timedOut = -not $Child.process.WaitForExit($TimeoutSeconds * 1000)
    if ($timedOut) {
        $Child.process.Kill($true)
        $Child.process.WaitForExit(5000) | Out-Null
    }
    [IO.File]::WriteAllText($Prefix + '.stdout.txt', $Child.stdout.GetAwaiter().GetResult())
    [IO.File]::WriteAllText($Prefix + '.stderr.txt', $Child.stderr.GetAwaiter().GetResult())
    if ($timedOut) { throw 'Acceptance watchdog terminated its own child process; output was retained.' }
    return $Child.process.ExitCode
}
function Wait-File([string]$Path, $Process) {
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath $Path)) {
        if ($timer.Elapsed.TotalSeconds -gt 15 -or $Process.HasExited) { throw "Child readiness failed: $Path" }
        Start-Sleep -Milliseconds 50
    }
}
$results = @()
if ($FunctionsOnly) { return }
Write-ReliabilityStarted $summaryRoot 'crash'
foreach ($mode in @('managed','failfast','stack','native','failfast-after-childkill')) {
    $directory = Join-Path $privateRoot ([guid]::NewGuid().ToString('N'))
    [void][IO.Directory]::CreateDirectory($directory)
    $probe = $null; $monitor = $null; $inspection = $null
    try {
        $probe = Start-Captured 'dotnet' @($probeDll, $mode, $directory)
        Wait-File (Join-Path $directory 'probe.ready') $probe.process
        $monitor = Start-Captured 'dotnet' @($hostDll, 'watch-v1', "$($probe.process.Id)", "$($probe.process.StartTime.ToUniversalTime().Ticks)", $directory)
        Wait-File (Join-Path $directory 'ready.json') $monitor.process
        [IO.File]::WriteAllText((Join-Path $directory 'go'), 'go')
        $probeExit = Finish-Captured $probe (Join-Path $directory 'probe')
        $monitorExit = Finish-Captured $monitor (Join-Path $directory 'monitor')
        $metadata = Get-Content -LiteralPath (Join-Path $directory 'capture.json') -Raw | ConvertFrom-Json
        $dump = Join-Path $directory 'process.dmp'
        $inspection = Start-Captured $debugger @('-y', (Split-Path $probeDll), '-z', $dump, '-c', '.exr -1; .ecxr; k; lm; q')
        $debuggerExit = Finish-Captured $inspection (Join-Path $directory 'debugger')
        $debugText = Get-Content -LiteralPath (Join-Path $directory 'debugger.stdout.txt') -Raw
        $passed = $probeExit -ne 0 -and $monitorExit -eq 0 -and $metadata.DumpStatus -eq 'Captured' -and
            $debuggerExit -eq 0 -and $debugText -match 'ExceptionCode:' -and $debugText -match 'Child-SP' -and $debugText -match 'coreclr'
        $results += [ordered]@{ mode=$mode; status=$(if($passed){'Passed'}else{'Failed'}); configuration=$Configuration
            processId=$probe.process.Id; probeExitCode=$probeExit; monitorExitCode=$monitorExit; debuggerExitCode=$debuggerExit
            faultThreadId=$metadata.FaultThreadId; exceptionCode=$metadata.ExceptionCode
            dumpBytes=(Get-Item -LiteralPath $dump).Length; dumpSha256=(Get-FileHash -LiteralPath $dump -Algorithm SHA256).Hash
            debuggerOutputSha256=(Get-FileHash -LiteralPath (Join-Path $directory 'debugger.stdout.txt') -Algorithm SHA256).Hash
            privateEvidence=$directory; captureMode=$metadata.CaptureMode; terminationExitCode=$metadata.TerminationExitCode; observation=$metadata.Observation }
        Write-Host "$Configuration $mode : $($results[-1].status)"
    }
    catch { $results += [ordered]@{ mode=$mode; configuration=$Configuration; status='Failed'; error=$_.Exception.Message; privateEvidence=$directory }; Write-Warning $_ }
    finally {
        foreach ($child in @($inspection,$monitor,$probe)) {
            if ($null -ne $child) { if (-not $child.process.HasExited) { $child.process.Kill($true); $child.process.WaitForExit(5000) | Out-Null }; $child.process.Dispose() }
        }
    }
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
$record = [ordered]@{ schemaVersion=2; binding=$evidenceBinding; task='ENH-F04'; runId=$run; configuration=$Configuration; sourceCommit=(git -C $repository rev-parse HEAD)
    hostSha256=(Get-FileHash $hostDll -Algorithm SHA256).Hash; probeSha256=(Get-FileHash $probeDll -Algorithm SHA256).Hash
    debugger=$debugger; debuggerVersion=(Get-Item -LiteralPath $debugger).VersionInfo.FileVersion; cases=$results }
$record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $summaryRoot 'crash-acceptance.json') -Encoding utf8
Write-Host "Evidence: $summaryRoot"
if (@($results | Where-Object status -ne 'Passed').Count) { exit 1 }
exit 0
