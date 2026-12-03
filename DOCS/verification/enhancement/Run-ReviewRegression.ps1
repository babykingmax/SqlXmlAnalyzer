#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
. (Join-Path $PSScriptRoot 'Run-CrashAcceptance.ps1') -Configuration $Configuration -FunctionsOnly
Write-ReliabilityStarted $summaryRoot 'review'
$helper = Join-Path (Split-Path $hostDll) 'SqlXmlAnalyzer.CrashHost.exe'
$results = @()
foreach ($mode in @('handled-normal','handled-then-failfast','fallback-directory','blocked-stderr','wpf-close-hang')) {
    $directory = Join-Path $privateRoot ('review-' + $mode)
    [void][IO.Directory]::CreateDirectory($directory)
    $child = $null
    try {
        $child = Start-Captured 'dotnet' @($probeDll, $mode, $directory, $helper)
        Wait-File (Join-Path $directory 'probe.ready') $child.process
        $incident = Get-Content (Join-Path $directory 'session-path.txt') -Raw
        $timer = [Diagnostics.Stopwatch]::StartNew()
        [IO.File]::WriteAllText((Join-Path $directory 'go'), 'go')
        $code = Finish-Captured $child (Join-Path $directory 'probe') 45
        $elapsed = $timer.Elapsed.TotalSeconds
        $passed = switch ($mode) {
            'handled-normal' { $code -eq 0 -and (Test-Path (Join-Path $incident 'completed.json')) -and -not (Test-Path (Join-Path $incident 'capture.json')) }
            'handled-then-failfast' {
                $capture = Get-Content (Join-Path $incident 'capture.json') -Raw | ConvertFrom-Json
                $thread = [uint32](Get-Content (Join-Path $directory 'expected-thread.txt') -Raw)
                $code -ne 0 -and $capture.DumpStatus -eq 'Captured' -and $capture.FaultThreadId -eq $thread -and
                    $capture.CaptureMode -eq 'ExternalPreTerminationBreakpoint' -and $capture.TerminationExitCode -ne 0 -and
                    -not (Test-Path (Join-Path $incident 'candidate.dmp'))
            }
            'fallback-directory' {
                $report = Get-Content (Join-Path $directory 'fallback-result.json') -Raw | ConvertFrom-Json
                $metadata = Get-Content $report.MetadataPath -Raw | ConvertFrom-Json
                $code -eq 1 -and $report.DumpCreated -and $metadata.Terminating -and $metadata.CaptureMode -eq 'InProcessFallback' -and
                    $report.IncidentId.ToString().Replace('-','') -eq (Split-Path $incident -Leaf) -and
                    $report.DumpPath.StartsWith((Join-Path $directory 'fallback'))
            }
            'blocked-stderr' { $code -eq 0 -and $elapsed -lt 5 -and (Get-Content (Join-Path $directory 'emergency-result.txt')) -match '^True:' }
            'wpf-close-hang' { $code -ne 0 -and $elapsed -ge 34 -and $elapsed -lt 43 -and (Test-Path (Join-Path $directory 'exit-entered')) -and (Test-Path (Join-Path $incident 'process.dmp')) }
        }
        $results += @{mode=$mode;status=$(if($passed){'Passed'}else{'Failed'});exitCode=$code;elapsedSeconds=$elapsed;privateEvidence=$directory}
    }
    catch { $results += @{mode=$mode;status='Failed';error=$_.Exception.Message;privateEvidence=$directory} }
    finally { if($null -ne $child){if(-not $child.process.HasExited){$child.process.Kill($true)};$child.process.Dispose()} }
    Write-Host "$Configuration review $mode : $($results[-1].status)"
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
@{schemaVersion=2;binding=$evidenceBinding;configuration=$Configuration;cases=$results} | ConvertTo-Json -Depth 10 |
    Set-Content (Join-Path $summaryRoot 'review-acceptance.json') -Encoding utf8
if(@($results | Where-Object status -ne 'Passed').Count){exit 1}
