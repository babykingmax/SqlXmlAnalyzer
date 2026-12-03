#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
. (Join-Path $PSScriptRoot 'Run-CrashAcceptance.ps1') -Configuration $Configuration -FunctionsOnly
Write-ReliabilityStarted $summaryRoot 'host'
$hostExe = Join-Path (Split-Path $hostDll) 'SqlXmlAnalyzer.CrashHost.exe'
$results = @()
foreach ($mode in @('normal','managed','fatal-io','fatal-cancel','cli','wpf','forced','missing-helper','wrong-helper')) {
    $directory = Join-Path $privateRoot ('host-' + $mode)
    [void][IO.Directory]::CreateDirectory($directory)
    $probe = $null; $inspection = $null
    try {
        $helper = switch ($mode) { 'missing-helper' { Join-Path $directory 'missing.exe' } 'wrong-helper' { Join-Path (Split-Path $probeDll) 'SqlXmlAnalyzer.CrashProbe.exe' } default { $hostExe } }
        $probe = Start-Captured 'dotnet' @($probeDll, $mode, $directory, $helper)
        if ($mode -like '*-helper') {
            $code = Finish-Captured $probe (Join-Path $directory 'probe')
            $errorText = Get-Content -LiteralPath (Join-Path $directory 'probe.stderr.txt') -Raw
            $passed = $code -eq 4 -and $errorText -match 'CRASH_HELPER_UNAVAILABLE'
            $results += @{ mode=$mode; status=$(if($passed){'Passed'}else{'Failed'}); exitCode=$code; privateEvidence=$directory }
            continue
        }
        Wait-File (Join-Path $directory 'probe.ready') $probe.process
        $incident = Get-Content -LiteralPath (Join-Path $directory 'session-path.txt') -Raw
        [IO.File]::WriteAllText((Join-Path $directory 'go'), 'go')
        if ($mode -eq 'forced') { $probe.process.Kill() }
        $code = Finish-Captured $probe (Join-Path $directory 'probe')
        $dump = Join-Path $incident 'process.dmp'
        $passed = $false
        $debuggerHash = $null
        if ($mode -eq 'normal') {
            $passed = $code -eq 0 -and (Test-Path -LiteralPath (Join-Path $incident 'completed.json')) -and -not (Test-Path -LiteralPath $dump)
        } elseif ($mode -eq 'forced') {
            $passed = -not (Test-Path -LiteralPath (Join-Path $incident 'completed.json')) -and -not (Test-Path -LiteralPath $dump)
        } else {
            $metadata = Get-Content -LiteralPath (Join-Path $incident 'exception.json') -Raw | ConvertFrom-Json
            $inspection = Start-Captured $debugger @('-y', (Split-Path $probeDll), '-z', $dump, '-c', '~*k; lm; q')
            $debuggerExit = Finish-Captured $inspection (Join-Path $directory 'debugger')
            $text = Get-Content -LiteralPath (Join-Path $directory 'debugger.stdout.txt') -Raw
            $errorText = Get-Content -LiteralPath (Join-Path $directory 'probe.stderr.txt') -Raw
            $stdout = Get-Content -LiteralPath (Join-Path $directory 'probe.stdout.txt') -Raw
            $passed = $code -ne 0 -and $metadata.Terminating -and $metadata.DumpStatus -eq 'Captured' -and
                $metadata.CaptureMode -eq 'ExternalWindowsDebugger' -and $metadata.Exception -match 'synthetic' -and
                $debuggerExit -eq 0 -and $text -match 'Child-SP' -and $text -match 'coreclr' -and $errorText -match '\[CRITICAL\]' -and [string]::IsNullOrEmpty($stdout)
            $debuggerHash = (Get-FileHash -LiteralPath (Join-Path $directory 'debugger.stdout.txt') -Algorithm SHA256).Hash
        }
        $results += @{ mode=$mode; status=$(if($passed){'Passed'}else{'Failed'}); exitCode=$code; privateEvidence=$directory
            incidentDirectory=$incident; dumpSha256=$(if(Test-Path -LiteralPath $dump){(Get-FileHash -LiteralPath $dump -Algorithm SHA256).Hash}else{$null})
            debuggerOutputSha256=$debuggerHash }
        Write-Host "$Configuration integrated $mode : $($results[-1].status)"
    }
    catch { $results += @{mode=$mode;status='Failed';error=$_.Exception.Message;privateEvidence=$directory}; Write-Warning $_ }
    finally {
        foreach($child in @($inspection,$probe)) { if($null -ne $child){if(-not $child.process.HasExited){$child.process.Kill($true)};$child.process.Dispose()} }
    }
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
@{ schemaVersion=2; binding=$evidenceBinding; task='ENH-F05/F06'; configuration=$Configuration; runId=$run; hostSha256=(Get-FileHash $hostExe -Algorithm SHA256).Hash
    probeSha256=(Get-FileHash $probeDll -Algorithm SHA256).Hash; cases=$results } | ConvertTo-Json -Depth 8 |
    Set-Content -LiteralPath (Join-Path $summaryRoot 'host-acceptance.json') -Encoding utf8
Write-Host "Evidence: $summaryRoot"
if (@($results|Where-Object status -ne 'Passed').Count){exit 1}
exit 0
