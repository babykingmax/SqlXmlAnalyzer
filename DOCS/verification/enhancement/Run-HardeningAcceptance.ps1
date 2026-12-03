#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
. (Join-Path $PSScriptRoot 'Run-CrashAcceptance.ps1') -Configuration $Configuration -FunctionsOnly
Write-ReliabilityStarted $summaryRoot 'hardening'
$helper = Join-Path (Split-Path $hostDll) 'SqlXmlAnalyzer.CrashHost.exe'
$results = @()
foreach ($mode in @('fatal-blocked-stderr','fatal-stop-hang','locked-exception-trace','promoted-fatal')) {
    $directory = Join-Path $privateRoot ('hardening-' + $mode)
    [void][IO.Directory]::CreateDirectory($directory)
    $child = $null; $inspection = $null
    try {
        $child = Start-Captured 'dotnet' @($probeDll, $mode, $directory, $helper)
        Wait-File (Join-Path $directory 'probe.ready') $child.process
        $incident = Get-Content (Join-Path $directory 'session-path.txt') -Raw
        $timer = [Diagnostics.Stopwatch]::StartNew()
        [IO.File]::WriteAllText((Join-Path $directory 'go'), 'go')
        $code = Finish-Captured $child (Join-Path $directory 'probe') 43
        $elapsed = $timer.Elapsed.TotalSeconds
        $dump = Join-Path $incident 'process.dmp'
        $passed = $code -ne 0
        if ($mode -eq 'promoted-fatal') {
            $promotion = Get-Content (Join-Path $directory 'promotion.json') -Raw | ConvertFrom-Json
            $metadata = Get-Content $promotion.Fatal.MetadataPath -Raw | ConvertFrom-Json
            $dump = $promotion.Fatal.DumpPath
            $link = Get-Content (Join-Path $incident 'linked-incident.json') -Raw | ConvertFrom-Json
            $passed = $passed -and $metadata.Terminating -and $metadata.Operation -eq 'Probe.Original' -and
                $metadata.FatalOperation -eq 'Probe.Fatal' -and $metadata.Exception -match 'original propagated fault' -and
                $promotion.Initial.IncidentId -eq $promotion.Fatal.IncidentId -and $promotion.Initial.DumpPath -eq $dump -and
                $link.IncidentId -eq $promotion.Fatal.IncidentId -and -not (Test-Path (Join-Path $incident 'process.dmp')) -and
                -not (Test-Path (Join-Path $incident 'completed.json')) -and
                -not (Test-Path (Join-Path (Split-Path $dump) 'completed.json')) -and
                @(Get-ChildItem -LiteralPath (Join-Path $directory 'original-incident') -Directory).Count -eq 1
        } else {
            $capture = Get-Content (Join-Path $incident 'capture.json') -Raw | ConvertFrom-Json
            $passed = $passed -and $capture.DumpStatus -eq 'Captured'
            switch ($mode) {
                'fatal-blocked-stderr' {
                    $metadata = Get-Content (Join-Path $incident 'exception.json') -Raw | ConvertFrom-Json
                    $log = Get-Content (Join-Path $directory 'fatal.log') -Raw
                    $passed = $passed -and $elapsed -lt 10 -and $metadata.Terminating -and $metadata.DumpStatus -eq 'Captured' -and
                        $metadata.Exception -match 'fatal with blocked stderr' -and $log -match '\[CRITICAL\]' -and
                        $log -match 'EventId=PROCESS_TERMINATING'
                }
                'fatal-stop-hang' {
                    $original = Get-Content (Join-Path $incident 'exception.json') -Raw | ConvertFrom-Json
                    $passed = $passed -and $elapsed -ge 34 -and $elapsed -lt 43 -and
                        (Test-Path (Join-Path $directory 'stop-entered')) -and $original.Terminating -and
                        $original.Exception -match 'fatal command shutdown stalled' -and $original.Exception -match 'StopHang'
                }
                'locked-exception-trace' {
                    $probe = Get-Content (Join-Path $directory 'monitor-trace-result.json') -Raw | ConvertFrom-Json
                    $ready = Get-Content (Join-Path $incident 'ready.json') -Raw | ConvertFrom-Json
                    # The production helper owns its emergency file; its stderr
                    # need not be inherited from the redirected test target.
                    $emergency = Join-Path ([IO.Path]::GetTempPath()) "SqlXmlAnalyzer/emergency/emergency-$($ready.HelperProcessId).txt"
                    $diagnostics = @(Get-Content -LiteralPath $emergency | Where-Object {
                        $_ -match 'EventId=CRASH_EXCEPTION_TRACE_UNAVAILABLE' -and $_ -match ([regex]::Escape($probe.IncidentId))
                    })
                    $passed = $passed -and $probe.HandledExceptions -eq 3 -and $probe.NativeExceptionHandled -and
                        $probe.HelperAvailable -and $probe.DebuggerAttached -and $capture.FaultThreadId -eq $probe.ExpectedThreadId -and
                        $diagnostics.Count -eq 1
                }
            }
        }
        $inspection = Start-Captured $debugger @('-y', (Split-Path $probeDll), '-z', $dump, '-c', '~*k; lm; q')
        $debuggerCode = Finish-Captured $inspection (Join-Path $directory 'debugger')
        $text = Get-Content (Join-Path $directory 'debugger.stdout.txt') -Raw
        $passed = $passed -and $debuggerCode -eq 0 -and $text -match 'Child-SP' -and $text -match 'coreclr'
        $results += @{mode=$mode;status=$(if($passed){'Passed'}else{'Failed'});exitCode=$code;elapsedSeconds=$elapsed
            privateEvidence=$directory;dumpSha256=(Get-FileHash $dump).Hash
            debuggerOutputSha256=(Get-FileHash (Join-Path $directory 'debugger.stdout.txt')).Hash}
    }
    catch { $results += @{mode=$mode;status='Failed';error=$_.Exception.Message;privateEvidence=$directory} }
    finally {
        foreach($owned in @($inspection,$child)) {
            if($null -ne $owned){if(-not $owned.process.HasExited){$owned.process.Kill($true)};$owned.process.Dispose()}
        }
    }
    Write-Host "$Configuration hardening $mode : $($results[-1].status)"
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
@{schemaVersion=2;binding=$evidenceBinding;configuration=$Configuration;cases=$results} | ConvertTo-Json -Depth 10 |
    Set-Content (Join-Path $summaryRoot 'hardening-acceptance.json') -Encoding utf8
Write-Host "Evidence: $summaryRoot"
if(@($results | Where-Object status -ne 'Passed').Count){exit 1}
