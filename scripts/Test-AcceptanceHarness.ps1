[CmdletBinding()]
param([string]$ArtifactsRoot,[Parameter(Mandatory=$true)][string]$FrozenRoot,
    [ValidatePattern('^probe(?:-[a-zA-Z0-9]+)*$')][string]$ProbeDirectory = 'probe')
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot -Parent
if (-not $ArtifactsRoot) { $ArtifactsRoot = Join-Path $repo ('artifacts\autoqa\self-checks\' + (Get-Date -Format 'yyyyMMddTHHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8)) }
$root = [IO.Path]::GetFullPath($ArtifactsRoot)
if (Test-Path -LiteralPath $root) { throw 'Self-check root must be new; existing evidence is never overwritten.' }
New-Item -ItemType Directory -Path $root | Out-Null
$runner = Join-Path (Join-Path $FrozenRoot $ProbeDirectory) 'SqlXmlAnalyzer.UiTests.exe'
if (-not (Test-Path -LiteralPath $runner)) { throw 'Build the M0 runner first.' }
$app = Join-Path $FrozenRoot 'app\SqlXmlAnalyzer.exe'
$checks = @()
function Run-Check([string]$name, [string[]]$Extra, [int]$ExpectedExit, [string]$ExpectedStep, [string]$ExpectedOutcome) {
    $out = Join-Path $root $name
    & $runner --artifacts $out --app $app @Extra | Out-File -LiteralPath (Join-Path $root ($name + '.stdout.txt')) -Encoding utf8
    $actualExit = $LASTEXITCODE
    $runs = @(Get-ChildItem -LiteralPath $out -Directory)
    if ($runs.Count -ne 1) { throw "Expected exactly one isolated evidence bundle: $name" }
    $result = Get-Content -LiteralPath (Join-Path $runs[0].FullName 'results.json') -Raw | ConvertFrom-Json
    $matching = @($result.Steps | Where-Object { $_.Step -eq $ExpectedStep -and $_.Outcome -eq $ExpectedOutcome })
    $pass = $actualExit -eq $ExpectedExit -and $result.ExitCode -eq $actualExit -and $matching.Count -eq 1
    $script:checks += [pscustomobject]@{Name=$name;Passed=$pass;ExpectedExit=$ExpectedExit;ActualExit=$actualExit;ObservedOutcome=$result.Outcome;Evidence=$runs[0].FullName;Scope='Harness self-check, excluded from app defects'}
    if (-not $pass) { throw "Self-check failed: $name" }
    return $runs[0].FullName
}
try {
    $freezeSource = Join-Path $root 'synthetic-freeze-source'
    $freezeDestination = Join-Path $root 'synthetic-freeze-destination'
    $freezeManifest = $freezeDestination + '.manifest.json'
    New-Item -ItemType Directory -Path $freezeSource | Out-Null
    [IO.File]::WriteAllText((Join-Path $freezeSource 'payload.txt'),'synthetic')
    [IO.File]::WriteAllText($freezeManifest,'existing evidence')
    $freezeRejected = $false
    try { & (Join-Path $PSScriptRoot 'Freeze-AcceptancePayload.ps1') -Source $freezeSource -Destination $freezeDestination }
    catch {
        if ($_.Exception.Message -notlike '*destination and its manifest must both be new*') { throw }
        $freezeRejected = $true
    }
    if (-not $freezeRejected -or (Test-Path -LiteralPath $freezeDestination) -or [IO.File]::ReadAllText($freezeManifest) -ne 'existing evidence') {
        throw 'Freeze replaced pre-existing evidence or left an unexpected destination.'
    }
    $checks += [pscustomobject]@{Name='freeze-preserves-existing-manifest';Passed=$true;Evidence=$freezeManifest;Scope='Synthetic filesystem self-check'}
    $freezeAlias = Join-Path $root 'synthetic-freeze-source-alias'
    New-Item -ItemType Junction -Path $freezeAlias -Target $freezeSource | Out-Null
    $freezeRejected = $false
    try { & (Join-Path $PSScriptRoot 'Freeze-AcceptancePayload.ps1') -Source $freezeSource -Destination (Join-Path $freezeAlias 'nested') }
    catch {
        if ($_.Exception.Message -notlike '*cannot traverse a junction or symbolic link*') { throw }
        $freezeRejected = $true
    }
    if (-not $freezeRejected -or (Test-Path -LiteralPath (Join-Path $freezeSource 'nested'))) {
        throw 'Freeze accepted a destination inside the source through a junction.'
    }
    $checks += [pscustomobject]@{Name='freeze-rejects-junction-ancestor';Passed=$true;Scope='Synthetic filesystem self-check'}
    $missingAppSource = Join-Path $root 'synthetic-missing-app-source'
    $missingAppFolder = Join-Path $root 'synthetic-missing-app/app'
    New-Item -ItemType Directory -Path $missingAppSource -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $missingAppSource 'SqlXmlAnalyzer.Core.dll'),'synthetic marker, not a loadable assembly')
    & (Join-Path $PSScriptRoot 'Freeze-AcceptancePayload.ps1') -Source $missingAppSource -Destination $missingAppFolder
    $missingAppExe = Join-Path $missingAppFolder 'SqlXmlAnalyzer.exe'
    $missingAppRun = Run-Check 'missing-app' @('--app',$missingAppExe) 2 'Supervisor' 'FAIL'
    $missingAppFailure = Get-Content -LiteralPath (Join-Path $missingAppRun 'supervisor-failure.json') -Raw | ConvertFrom-Json
    if ($missingAppFailure.Error -notlike '*Frozen application executable/Core is missing*' -or
        (Test-Path -LiteralPath $missingAppExe) -or
        (Test-Path -LiteralPath (Join-Path $missingAppRun 'supervisor.json')) -or
        (Test-Path -LiteralPath (Join-Path $missingAppRun 'worker-gate'))) {
        throw 'Missing executable was not rejected at the frozen-app gate before starting a worker.'
    }
    $null = Run-Check 'zero-cases' @('--case','NO_SUCH_CASE') 4 'Selection' 'NOT_RUN'
    $null = Run-Check 'm1-not-implemented' @('--mode','Smoke') 4 'Selection' 'NOT_RUN'
    $null = Run-Check 'missing-fixture-set' @('--fixtures',(Join-Path $root 'missing-fixtures.json')) 2 'Validation' 'FAIL'
    $fixtureSet = Join-Path $root 'synthetic-fixtures.json'
    @{ fixtures=@(@{path='absent-synthetic.xdl';sha256=('0' * 64)}) } | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath $fixtureSet -Encoding utf8
    $null = Run-Check 'missing-fixture' @('--fixtures',$fixtureSet) 2 'Validation' 'FAIL'
    [IO.File]::WriteAllText((Join-Path $root 'absent-synthetic.xdl'),'<synthetic />')
    $null = Run-Check 'wrong-fixture-hash' @('--fixtures',$fixtureSet) 2 'Validation' 'FAIL'
    $approvedHash = (Get-FileHash -LiteralPath $app -Algorithm SHA256).Hash
    @{ExpectedAppSha256=$approvedHash} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'approved-app-identity.json') -Encoding utf8
    $approvedFileHash = (Get-FileHash -LiteralPath (Join-Path $root 'approved-app-identity.json')).Hash
    @{ExpectedAppSha256=('0' * 64)} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $root 'temporary-negative-identity.json') -Encoding utf8
    $negative = Get-Content -LiteralPath (Join-Path $root 'temporary-negative-identity.json') -Raw | ConvertFrom-Json
    $negativeRun = Run-Check 'negative-identity' @('--expected-app-sha256',$negative.ExpectedAppSha256,'--ai-review') 2 'Validation' 'FAIL'
    if ((Get-FileHash -LiteralPath (Join-Path $root 'approved-app-identity.json')).Hash -ne $approvedFileHash) { throw 'Approved identity was modified.' }
    $negativeResult = Get-Content -LiteralPath (Join-Path $negativeRun 'results.json') -Raw | ConvertFrom-Json
    if ($negativeResult.AIReviewStatus -ne 'NOT_IMPLEMENTED_M0') { throw 'AI review state incorrectly reported.' }
    $badAppRoot = Join-Path $root 'synthetic-invalid-executable'
    New-Item -ItemType Directory -Path (Join-Path $badAppRoot 'CrashHost') -Force | Out-Null
    foreach ($name in @('SqlXmlAnalyzer.exe','SqlXmlAnalyzer.dll','SqlXmlAnalyzer.runtimeconfig.json','SqlXmlAnalyzer.deps.json','RuleConfiguration.json','CrashHost\SqlXmlAnalyzer.CrashHost.exe')) { [IO.File]::WriteAllText((Join-Path $badAppRoot $name),'synthetic invalid executable; no executable instructions') }
    [IO.File]::WriteAllBytes((Join-Path $badAppRoot 'SqlXmlAnalyzer.Core.dll'),[Text.Encoding]::Unicode.GetBytes('SQLXMLANALYZER_DATA_ROOT'))
    $badFrozenRoot = Join-Path $root 'synthetic-invalid-frozen'
    & (Join-Path $PSScriptRoot 'Freeze-AcceptancePayload.ps1') -Source $badAppRoot -Destination $badFrozenRoot
    $null = Run-Check 'launch-rejected' @('--app',(Join-Path $badFrozenRoot 'SqlXmlAnalyzer.exe')) 2 'Launch' 'FAIL'
    $timeoutRun = Run-Check 'watchdog-timeout' @('--self-check-watchdog','--timeout','5') 3 'Watchdog' 'BLOCKED'
    $owned = Get-Content -LiteralPath (Join-Path $timeoutRun 'supervisor.json') -Raw | ConvertFrom-Json
    if (Get-Process -Id $owned.WorkerPid -ErrorAction SilentlyContinue) { throw 'Watchdog-owned worker is still alive.' }
    # Exercise the separate capture deadline without starting an app or touching the desktop.
    # The existing synthetic worker waits forever; only its supervisor reads this deadline.
    $captureRoot = Join-Path $root 'capture-watchdog'
    $captureProcess = Start-Process -FilePath $runner -ArgumentList @('--self-check-watchdog','--timeout','40','--artifacts',('"' + $captureRoot + '"')) -PassThru -WindowStyle Hidden -RedirectStandardOutput (Join-Path $root 'capture-watchdog.stdout.txt') -RedirectStandardError (Join-Path $root 'capture-watchdog.stderr.txt')
    try {
        $readyClock = [Diagnostics.Stopwatch]::StartNew()
        $captureRun = $null
        while ($readyClock.Elapsed.TotalSeconds -lt 10 -and -not $captureProcess.HasExited) {
            if (Test-Path -LiteralPath $captureRoot) {
                $captureRuns = @(Get-ChildItem -LiteralPath $captureRoot -Directory)
                if ($captureRuns.Count -eq 1 -and (Test-Path -LiteralPath (Join-Path $captureRuns[0].FullName 'supervisor.json'))) { $captureRun = $captureRuns[0].FullName; break }
            }
            Start-Sleep -Milliseconds 50
        }
        if (-not $captureRun) { throw 'Synthetic capture supervisor did not become ready.' }
        $captureStart = [DateTimeOffset]::UtcNow
        $captureDeadline = [ordered]@{RunId=(Split-Path $captureRun -Leaf);Operation='synthetic-capture-no-desktop';StartedUtc=$captureStart.ToString('o');DeadlineUtc=$captureStart.AddSeconds(20).ToString('o')}
        $captureJson = $captureDeadline | ConvertTo-Json
        [IO.File]::WriteAllText((Join-Path $captureRun 'capture-deadline.tmp'),$captureJson)
        [IO.File]::Move((Join-Path $captureRun 'capture-deadline.tmp'),(Join-Path $captureRun 'capture-deadline.json'))
        $captureClock = [Diagnostics.Stopwatch]::StartNew()
        if (-not $captureProcess.WaitForExit(30000)) { throw 'Capture watchdog did not terminate the synthetic worker.' }
        $captureProcess.Refresh()
        $captureResult = Get-Content -LiteralPath (Join-Path $captureRun 'results.json') -Raw | ConvertFrom-Json
        $captureOwned = Get-Content -LiteralPath (Join-Path $captureRun 'supervisor.json') -Raw | ConvertFrom-Json
        $captureStep = @($captureResult.Steps | Where-Object { $_.Step -eq 'Watchdog' -and $_.Outcome -eq 'BLOCKED' -and $_.Actual -like '*CAPTURE_TIMEOUT*' })
        if ($captureResult.ExitCode -ne 3 -or $captureStep.Count -ne 1 -or $captureClock.Elapsed.TotalSeconds -ge 30 -or (Get-Process -Id $captureOwned.WorkerPid -ErrorAction SilentlyContinue)) { throw 'Capture deadline did not preserve bounded failure and cleanup.' }
        $checks += [pscustomobject]@{Name='capture-watchdog-deadline';Passed=$true;ExpectedExit=3;ActualExit=$captureResult.ExitCode;Evidence=$captureRun;ElapsedSeconds=$captureClock.Elapsed.TotalSeconds;Scope='Synthetic capture hang; no app or screen capture; excluded from app defects'}
    } finally {
        if (-not $captureProcess.HasExited) { $captureProcess.Kill() }
        $captureProcess.Dispose()
    }
    $beforeReview = (Get-FileHash -LiteralPath (Join-Path $negativeRun 'results.json')).Hash
    $reviewRoot = Join-Path $root 'review-only'
    & $runner --mode ReviewOnly --app $app --evidence $negativeRun --artifacts $reviewRoot | Out-Null
    $reviewExit = $LASTEXITCODE
    $reviewRuns = @(Get-ChildItem -LiteralPath $reviewRoot -Directory)
    if ($reviewRuns.Count -ne 1) { throw 'Review-only must emit exactly one derived run.' }
    $reviewRun = $reviewRuns[0].FullName
    $reviewResult = Get-Content -LiteralPath (Join-Path $reviewRun 'results.json') -Raw | ConvertFrom-Json
    $worker = Get-Content -LiteralPath (Join-Path $reviewRun 'review-worker-entered.json') -Raw | ConvertFrom-Json
    $source = Get-Content -LiteralPath (Join-Path $reviewRun 'review-source.json') -Raw | ConvertFrom-Json
    $unchanged = Get-Content -LiteralPath (Join-Path $reviewRun 'source-integrity-after.json') -Raw | ConvertFrom-Json
    # Without independent review records there is no visual verdict; validate the actual read-only worker, not an arbitrary exit 2.
    if ($reviewExit -ne 4 -or $reviewResult.ExitCode -ne 4 -or $reviewResult.Outcome -ne 'NOT_RUN' -or
        $worker.RunId -ne $reviewResult.RunId -or $worker.BusinessApplicationStarted -ne $false -or
        $worker.InputSent -ne $false -or $worker.CaptureExecuted -ne $false -or $source.Outcome -ne 'FAIL' -or
        $source.ResultsSHA256 -ne $beforeReview -or $unchanged.Unchanged -ne $true -or
        (Get-FileHash -LiteralPath (Join-Path $negativeRun 'results.json')).Hash -ne $beforeReview) {
        throw 'Review-only did not independently prove unchanged failed source evidence without native actions.'
    }
    $checks += [pscustomobject]@{Name='review-only-preserves-result';Passed=$true;ExpectedExit=4;ActualExit=$reviewExit;Evidence=$reviewRun;Scope='Harness self-check; no visual verdict'}
} finally {
    $checks | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $root 'self-check-results.json') -Encoding utf8
}
Write-Host ("Harness self-checks passed: {0}; evidence: {1}" -f $checks.Count,$root)
exit 0
