#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
. (Join-Path $PSScriptRoot 'Run-CrashAcceptance.ps1') -Configuration $Configuration -FunctionsOnly
Write-ReliabilityStarted $summaryRoot 'boundary'
$helper = Join-Path (Split-Path $hostDll) 'SqlXmlAnalyzer.CrashHost.exe'
$results = @()
foreach ($mode in @('low-memory','production-wpf-startup','production-wpf-recovery','external-capture-hang')) {
    $directory = Join-Path $privateRoot ('boundary-' + $mode)
    [void][IO.Directory]::CreateDirectory($directory)
    $child = $null; $monitor = $null; $inspection = $null
    try {
        if ($mode -eq 'external-capture-hang') {
            $child = Start-Captured 'dotnet' @($probeDll, 'forced', $directory)
            Wait-File (Join-Path $directory 'probe.ready') $child.process
            $monitor = Start-Captured 'dotnet' @($probeDll, 'watch-hang-test', "$($child.process.Id)", "$($child.process.StartTime.ToUniversalTime().Ticks)", $directory)
            Wait-File (Join-Path $directory 'ready.json') $monitor.process
            $incident = $directory
            # Leave the target in its ready wait; the helper's snapshot is an independent path.
            $timer = [Diagnostics.Stopwatch]::StartNew()
            [IO.File]::WriteAllText((Join-Path $directory 'snapshot.request'), 'go')
            Wait-File (Join-Path $directory 'capture-entered') $monitor.process
            $monitorCode = Finish-Captured $monitor (Join-Path $directory 'monitor') 40
            $code = Finish-Captured $child (Join-Path $directory 'probe') 5
            $capture = Get-Content (Join-Path $directory 'capture.json') -Raw | ConvertFrom-Json
            $passed = $monitorCode -eq 124 -and $code -ne 0 -and $capture.DumpStatus -eq 'TimedOut' -and
                -not (Test-Path (Join-Path $directory 'process.dmp')) -and $timer.Elapsed.TotalSeconds -lt 40
        } else {
            # The loaded assembly is included in the evidence binding from the tests output.
            $product = Join-Path $repository "SqlXmlAnalyzer.Tests/bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.dll"
            [IO.File]::WriteAllText((Join-Path $directory 'product-path.txt'), $product)
            $child = Start-Captured 'dotnet' @($probeDll, $mode, $directory, $helper)
            Wait-File (Join-Path $directory 'probe.ready') $child.process
            $incident = Get-Content (Join-Path $directory 'session-path.txt') -Raw
            if ($mode -eq 'production-wpf-recovery') {
                $interrupted = Join-Path $directory ([guid]::NewGuid().ToString('N'))
                [void][IO.Directory]::CreateDirectory($interrupted)
                [IO.File]::WriteAllText((Join-Path $interrupted 'run.json'), '{"Owner":"SqlXmlAnalyzer","Protocol":1}')
                [IO.File]::WriteAllText((Join-Path $interrupted 'process.dmp.partial'), 'incomplete')
            }
            $timer = [Diagnostics.Stopwatch]::StartNew()
            [IO.File]::WriteAllText((Join-Path $directory 'go'), 'go')
            $code = Finish-Captured $child (Join-Path $directory 'probe') 43
            if ($mode -eq 'production-wpf-recovery') {
                $dialog = Get-Content (Join-Path $directory 'recovery-dialog.txt') -Raw
                $configurationWarning = Get-Content (Join-Path $directory 'configuration-warning-dialog.txt') -Raw
                $stderr = [string](Get-Content (Join-Path $directory 'probe.stderr.txt') -Raw)
                $passed = $code -eq 0 -and $dialog -match '发现 1 起' -and $dialog -match '残片不代表转储成功' -and
                    (Get-Content (Join-Path $directory 'recovery-startup-completed')) -eq 'True' -and
                    -not (Test-Path (Join-Path $interrupted 'process.dmp')) -and $configurationWarning -match 'Built-in default rule settings' -and
                    $stderr -notmatch '\[(ERROR|CRITICAL)\]' -and ($Configuration -eq 'Debug' -or $stderr -notmatch '\[(DEBUG|WARN)\]')
            } else {
            $capture = Get-Content (Join-Path $incident 'capture.json') -Raw | ConvertFrom-Json
            $exception = Get-Content (Join-Path $incident 'exception.json') -Raw | ConvertFrom-Json
            $dump = Join-Path $incident 'process.dmp'
            $inspection = Start-Captured $debugger @('-y', (Split-Path $probeDll), '-z', $dump, '-c', '~; k; lm; q')
            $debuggerCode = Finish-Captured $inspection (Join-Path $directory 'debugger')
            $debugText = Get-Content (Join-Path $directory 'debugger.stdout.txt') -Raw
            $passed = $code -ne 0 -and $capture.DumpStatus -eq 'Captured' -and $exception.Terminating -and
                $debuggerCode -eq 0 -and $debugText -match 'coreclr' -and $debugText -match 'Child-SP'
            if ($mode -eq 'low-memory') {
                $memory = Get-Content (Join-Path $directory 'memory-limit.json') -Raw | ConvertFrom-Json
                $passed = $passed -and $code -eq 1 -and $memory.ActualAllocationFailed -and $memory.EmergencyPersisted -and
                    $exception.Exception -match 'OutOfMemoryException'
            } else {
                $passed = $passed -and (Test-Path (Join-Path $directory 'production-startup-entered')) -and
                    $exception.Exception -match 'production App startup initialization failure' -and $exception.OperationId -and $exception.Operation -eq 'WPF.Startup'
            }
            }
        }
        $results += @{mode=$mode;status=$(if($passed){'Passed'}else{'Failed'});exitCode=$code;elapsedSeconds=$timer.Elapsed.TotalSeconds;privateEvidence=$directory
            dumpSha256=$(if(Test-Path (Join-Path $incident 'process.dmp')){(Get-FileHash (Join-Path $incident 'process.dmp')).Hash}else{$null})}
    }
    catch { $results += @{mode=$mode;status='Failed';error=$_.Exception.Message;privateEvidence=$directory} }
    finally {
        foreach($owned in @($inspection,$monitor,$child)) {
            if($null -ne $owned){if(-not $owned.process.HasExited){$owned.process.Kill($true)};$owned.process.Dispose()}
        }
    }
    Write-Host "$Configuration boundary $mode : $($results[-1].status)"
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
@{schemaVersion=2;binding=$evidenceBinding;configuration=$Configuration;cases=$results} | ConvertTo-Json -Depth 10 |
    Set-Content (Join-Path $summaryRoot 'boundary-acceptance.json') -Encoding utf8
if(@($results | Where-Object status -ne 'Passed').Count){exit 1}
