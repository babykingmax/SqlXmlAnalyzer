[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$ProbePath,
    [Parameter(Mandatory)][string]$AppPath,
    [Parameter(Mandatory)][ValidateSet('Debug','Release')][string]$Configuration,
    [Parameter(Mandatory)][string]$SummaryPath
)
$ErrorActionPreference = 'Stop'
$privateRoot = Join-Path $env:LOCALAPPDATA ('Codex/SqlXmlAnalyzer/harness-checks/' + [guid]::NewGuid().ToString('N'))
$debugger = (Get-Command cdb.exe -ErrorAction Stop).Source
$records = @()
function Start-Captured([string]$executable, [string[]]$arguments) {
    $start = [Diagnostics.ProcessStartInfo]::new($executable)
    $start.UseShellExecute = $false
    $start.CreateNoWindow = $true
    $start.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
    $start.RedirectStandardOutput = $true
    $start.RedirectStandardError = $true
    foreach ($argument in $arguments) { $start.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($start)
    return @{ Process=$process; Out=$process.StandardOutput.ReadToEndAsync(); Err=$process.StandardError.ReadToEndAsync() }
}
foreach ($mode in @('logs','log-failure','handled','managed','failfast','native','watchdog','step-hang',
    'review-handled','review-managed','review-failfast','review-native','review-boundary')) {
    $capture = $null
    $inspection = $null
    try {
        $root = Join-Path $privateRoot $mode
        $arguments = @('--app',$AppPath,'--artifacts',$root)
        if ($mode -eq 'watchdog') { $arguments += @('--self-check-watchdog','--timeout','5') }
        elseif ($mode -eq 'step-hang') { $arguments += @('--self-check','step-hang','--timeout','20','--step-timeout','1') }
        elseif ($mode.StartsWith('review-')) {
            $selfCheck = if ($mode -eq 'review-boundary') { $mode } else { $mode.Substring(7) }
            $arguments += @('--mode','ReviewOnly','--self-check',$selfCheck,'--timeout','45')
        }
        else { $arguments += @('--self-check',$mode,'--timeout','45') }
        $capture = Start-Captured $ProbePath $arguments
        if (-not $capture.Process.WaitForExit(60000)) { throw 'Harness self-check exceeded its external deadline' }
        $stdout = $capture.Out.GetAwaiter().GetResult()
        $stderr = $capture.Err.GetAwaiter().GetResult()
        $runs = @([IO.Directory]::EnumerateDirectories($root))
        if ($runs.Count -ne 1) { throw 'Self-check must produce exactly one run' }
        $run = $runs[0]
        [IO.File]::WriteAllText((Join-Path $run 'supervisor.stdout.txt'), $stdout)
        [IO.File]::WriteAllText((Join-Path $run 'supervisor.stderr.txt'), $stderr)
        if (Test-Path -LiteralPath (Join-Path $run 'owned-app.json')) { throw 'Self-check unexpectedly launched business application' }
        if ($mode.StartsWith('review-')) {
            $entered = Get-Content -LiteralPath (Join-Path $run 'review-worker-entered.json') -Raw | ConvertFrom-Json
            if ($entered.RunId -ne (Split-Path $run -Leaf) -or $entered.BusinessApplicationStarted -or $entered.InputSent -or $entered.CaptureExecuted) { throw 'ReviewOnly worker route entry was not proved' }
        }
        $result = Get-Content -LiteralPath (Join-Path $run 'results.json') -Raw | ConvertFrom-Json
        $dump = Get-Content -LiteralPath (Join-Path $run 'worker-crash-result.json') -Raw | ConvertFrom-Json
        $identity = Get-Content -LiteralPath (Join-Path $run 'harness-diagnostics.json') -Raw | ConvertFrom-Json
        $supervisor = Get-Content -LiteralPath (Join-Path $run 'supervisor.json') -Raw | ConvertFrom-Json
        if ($identity.Configuration -ne $Configuration -or $identity.CoreConfiguration -ne 'Debug') { throw 'Executor/frozen Core configuration combination differs' }
        if (-not $supervisor.WorkerCrashHelperOutsideJob) { throw 'Worker monitor must be outside job' }
        foreach ($pidToCheck in @($supervisor.WorkerPid,$supervisor.WorkerCrashHelperPid)) {
            if (Get-Process -Id $pidToCheck -ErrorAction SilentlyContinue) { throw "Owned process survived: $pidToCheck" }
        }
        $workerLog = Get-Content -LiteralPath (Join-Path $run 'logs/worker.stderr.txt') -Raw
        $record = [ordered]@{ Mode=$mode; Configuration=$Configuration; CoreConfiguration=$identity.CoreConfiguration;
            ExitCode=$capture.Process.ExitCode; DumpStatus=$dump.Status; PrivateEvidence=$run; Outcome='PASS' }
        if ($mode -in @('managed','failfast','native','review-managed','review-failfast','review-native','review-boundary')) {
            if ($capture.Process.ExitCode -ne 2 -or $dump.Status -ne 'Captured') { throw 'Crash did not yield failed run and validated minidump' }
            $inspection = Start-Captured $debugger @('-y',(Split-Path $ProbePath),'-z',$dump.Path,'-c','.exr -1; .ecxr; k; lm; q')
            if (-not $inspection.Process.WaitForExit(45000)) { throw 'CDB inspection timeout' }
            $debugText = $inspection.Out.GetAwaiter().GetResult()
            [IO.File]::WriteAllText((Join-Path $run 'cdb.txt'),$debugText)
            [IO.File]::WriteAllText((Join-Path $run 'cdb.stderr.txt'),$inspection.Err.GetAwaiter().GetResult())
            if ($inspection.Process.ExitCode -ne 0 -or $debugText -notmatch 'ExceptionCode:' -or $debugText -notmatch 'Child-SP' -or $debugText -notmatch 'coreclr') { throw 'CDB exception/stack/module verification failed' }
            if ((Get-FileHash -LiteralPath $dump.Path).Hash -ne $dump.SHA256) { throw 'Dump hash mismatch' }
            $record.DumpSHA256=$dump.SHA256
            $record.CdbExitCode=$inspection.Process.ExitCode
            $record.CdbSHA256=(Get-FileHash -LiteralPath (Join-Path $run 'cdb.txt')).Hash
        } elseif ($mode -in @('watchdog','step-hang')) {
            if ($capture.Process.ExitCode -ne 3 -or $dump.Status -ne 'TimedOut') { throw 'Watchdog did not terminate and classify timeout' }
            if ($mode -eq 'step-hang') {
                $step = Get-Content -LiteralPath (Join-Path $run 'active-step.json') -Raw | ConvertFrom-Json
                if ($step.StepId -ne 'SelfCheck.SynchronousHang' -or $step.State -ne 'Active') { throw 'No synchronous active-step hang evidence' }
                $completion = Get-Content -LiteralPath (Join-Path $run 'supervisor-completion.json') -Raw | ConvertFrom-Json
                if ($step.RunId -ne $result.RunId -or $step.WorkerPid -ne $supervisor.WorkerPid -or
                    $step.WorkerStartTicks -ne $supervisor.WorkerStartTicks -or
                    ([DateTimeOffset]$completion.TimestampUtc - [DateTimeOffset]$step.StartedUtc).TotalSeconds -ge 10 -or
                    -not @($result.Steps | Where-Object { $_.Step -eq 'Watchdog' -and $_.Actual -match 'STEP_TIMEOUT' }).Count) { throw 'Leaf watchdog did not enforce deadline and cleanup independently of overall20s' }
            }
        } else {
            if ($dump.Status -ne 'NotRequested') { throw 'Non-crash must not claim minidump capture' }
            if ($mode -in @('handled','review-handled') -and $capture.Process.ExitCode -ne 2) { throw 'Expected assertion failure exit2' }
            if ($mode -in @('logs','log-failure')) {
                if ($capture.Process.ExitCode -ne 4) { throw 'Self-check must not claim application acceptance' }
                $texts = @($workerLog)
                if ($mode -eq 'logs') { $texts += Get-Content -LiteralPath (Join-Path $run 'logs/harness-worker.log') -Raw }
                foreach ($text in $texts) {
                    foreach ($level in @('ERROR','CRITICAL')) { if ($text -notmatch "EventId=SELF_CHECK_$level ") { throw "Required level missing: $level" } }
                    foreach ($level in @('DEBUG','WARNING')) {
                        $present = $text -match "EventId=SELF_CHECK_$level "
                        if ($present -ne ($Configuration -eq 'Debug')) { throw "Incorrect $Configuration filtering: $level" }
                    }
                    if ([regex]::Matches($text,'EventId=SELF_CHECK_ONCE ').Count -ne 1) { throw 'Same exception was not deduplicated' }
                }
                if ($mode -eq 'log-failure' -and $workerLog -notmatch 'LOG_SINK_FAILED') { throw 'Sink failure was not reported' }
            }
        }
        $records += [pscustomobject]$record
        Write-Output "$Configuration $mode PASS"
    } catch {
        $records += [pscustomobject]@{Mode=$mode;Configuration=$Configuration;Outcome='FAIL';Error=$_.Exception.ToString();PrivateRoot=$privateRoot}
        Write-Output "$Configuration $mode FAIL: $($_.Exception.Message)"
    } finally {
        foreach ($child in @($inspection,$capture)) {
            if ($null -ne $child) {
                if (-not $child.Process.HasExited) { $child.Process.Kill($true); $child.Process.WaitForExit(5000) | Out-Null }
                $child.Process.Dispose()
            }
        }
    }
}
[ordered]@{ ProbePath=$ProbePath; ProbeSHA256=(Get-FileHash -LiteralPath $ProbePath).Hash;
    ProbeDllSHA256=(Get-FileHash -LiteralPath ([IO.Path]::ChangeExtension($ProbePath,'.dll'))).Hash;
    AppPath=$AppPath; Configuration=$Configuration; BusinessUiRuns=0; Cdb=$debugger; Cases=$records
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $SummaryPath -Encoding utf8
if (@($records | Where-Object Outcome -ne 'PASS').Count) { exit 1 }
exit 0
