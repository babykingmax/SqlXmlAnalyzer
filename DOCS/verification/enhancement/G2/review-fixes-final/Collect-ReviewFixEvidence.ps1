$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
. (Join-Path $PWD 'DOCS/verification/enhancement/ReliabilityEvidence.ps1')
$evidenceRoot = Join-Path $PWD 'DOCS/verification/enhancement'
$output = Join-Path $evidenceRoot 'G2/review-fixes-final'
if (Test-Path -LiteralPath (Join-Path $output 'summary.json')) { throw 'This fix summary already exists; choose a fresh evidence destination.' }
[void][IO.Directory]::CreateDirectory($output)
$manifest = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)
function Record([string]$Path,[string]$Expected = '') {
    $file = Get-Item -LiteralPath $Path
    if ($file.PSIsContainer) { throw 'Expected file evidence.' }
    $hash = (Get-FileHash -LiteralPath $file.FullName).Hash
    if ($Expected -and $Expected -ne $hash) { throw "Evidence hash changed: $($file.Name)" }
    $item = @{path=[IO.Path]::GetRelativePath($output,$file.FullName).Replace('\','/');sha256=$hash;bytes=$file.Length}
    $manifest[$file.FullName] = $item
    return $item
}
function Save([string]$Name,$Value) {
    [IO.File]::WriteAllText((Join-Path $output $Name), ($Value | ConvertTo-Json -Depth 32), [Text.UTF8Encoding]::new($false))
}
function Latest([string]$Gate,[string]$Configuration,[string]$Kind,[string]$Name) {
    $candidates = @(Get-ChildItem -LiteralPath (Join-Path $evidenceRoot $Gate) -Directory |
        Where-Object { $_.Name -match ('^\d{8}T\d{9}Z-' + $Configuration + '(?:-cli-[a-f0-9]{32})?$') } |
        Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName ($Kind + '-started.json')) } |
        Sort-Object Name -Descending)
    if ($candidates.Count -eq 0) { throw "No started $Configuration $Kind run." }
    $path = Join-Path $candidates[0].FullName $Name
    $data = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
    Assert-ReliabilityBinding $data.binding $Configuration
    [void](Record (Join-Path $candidates[0].FullName ($Kind + '-started.json')))
    [pscustomobject]@{directory=$candidates[0].FullName;data=$data;record=(Record $path)}
}
$sources = @(Get-ReliabilitySources)
Save 'source-inputs.json' $sources
$summary = [ordered]@{schemaVersion=1;task='ENH-A01-A05 four review fixes';createdUtc=[DateTimeOffset]::UtcNow.ToString('o')
    status='Collecting';baselineSchema='ENH-A04/2.0';sourceCommit=(git rev-parse HEAD);sourceInputs=(Record (Join-Path $output 'source-inputs.json'))
    G2Status='PendingHumanAcceptance';humanKeyboardMouseSignoff=$false;coverageGenerated=$false}
$summary.collector = Record $PSCommandPath
Save 'summary.json' $summary
$tests=@();$cli=@();$workspace=@();$reliability=@()
foreach($configuration in @('Debug','Release')) {
    $testRun=Resolve-ReliabilityTestRun (Join-Path $PWD ('.tmp.enh-g1-final-' + $configuration.ToLowerInvariant())) $configuration
    $record=$testRun.evidence
    Assert-ReliabilityBinding $record.binding $configuration
    if($record.buildExitCode -ne 0 -or $record.testExitCode -ne 0){throw 'Build/test did not pass.'}
    [xml]$trx=Get-Content -LiteralPath $testRun.trx -Raw
    $counters=$trx.TestRun.ResultSummary.Counters
    if([int]$counters.total -le 0 -or [int]$counters.total -ne [int]$counters.passed -or [int]$counters.failed -ne 0){throw 'Not all tests passed.'}
    $tests += @{configuration=$configuration;binding=$record.binding;total=[int]$counters.total;passed=[int]$counters.passed;failed=[int]$counters.failed
        evidence=(Record (Join-Path $testRun.runDirectory 'test-evidence.json'));trx=(Record $testRun.trx $record.trxSha256)
        buildLog=(Record (Join-Path $testRun.runDirectory 'build.txt') $record.buildLogSha256)
        testLog=(Record (Join-Path $testRun.runDirectory 'test.txt') $record.testLogSha256)}
    $run=Latest 'G2' $configuration 'offline-cli' 'cli-acceptance.json'
    if($run.data.status -ne 'Passed' -or $run.data.fatalError -or @($run.data.cases).Count -ne 27 -or @($run.data.cases|Where-Object status -ne 'Passed').Count){throw 'CLI acceptance incomplete.'}
    foreach($artifact in @($run.data.artifacts)+@($run.data.fixtures)){[void](Record (Join-Path $run.directory $artifact.path) $artifact.sha256)}
    $cli += @{configuration=$configuration;total=27;passed=27;evidence=$run.record}
    $run=Latest 'G2' $configuration 'offline-workspace' 'offline-workspace-acceptance.json'
    if($run.data.status -ne 'Passed' -or $run.data.exitCode -ne 0 -or @($run.data.workflow.steps).Count -ne 4 -or @($run.data.workflow.steps|Where-Object status -ne 'Passed').Count){throw 'WPF acceptance incomplete.'}
    foreach($artifact in $run.data.artifacts){[void](Record (Join-Path $run.directory $artifact.path) $artifact.sha256)}
    foreach($binary in $run.data.runtimeBinaries){
        [void](Record $binary.path $binary.sha256)
        [void](Record $binary.sourcePath $binary.sha256)
    }
    $display=Get-Content -LiteralPath (Join-Path $run.directory 'display.json') -Raw | ConvertFrom-Json
    $workspace += @{configuration=$configuration;total=4;passed=4;dpi=$display.Win32Dpi;evidence=$run.record}
    foreach($kind in @('crash','host')){
        $run=Latest 'G1' $configuration $kind ($kind + '-acceptance.json')
        $expected = if($kind -eq 'crash'){5}else{9}
        if(@($run.data.cases).Count -ne $expected -or @($run.data.cases|Where-Object status -ne 'Passed').Count){throw 'Crash/host acceptance incomplete.'}
        $reliability += @{configuration=$configuration;kind=$kind;total=$expected;passed=$expected;evidence=$run.record}
    }
}
if(($sources|ConvertTo-Json -Depth 4 -Compress) -cne (@(Get-ReliabilitySources)|ConvertTo-Json -Depth 4 -Compress)){throw 'Sources changed during collection.'}
foreach($entry in @($manifest.GetEnumerator())){
    if((Get-FileHash -LiteralPath $entry.Key).Hash -ne $entry.Value.sha256){throw 'Artifact changed during collection.'}
}
$summary.tests=$tests;$summary.offlineCli=$cli;$summary.workspace=$workspace;$summary.crashAndHost=$reliability
$summary.limitations=@('Only changed-path runtime acceptance was rerun; earlier publish/layout/dependency groups remain historical evidence.'
    'Physical keyboard/mouse DBA acceptance remains pending; only recorded real display DPI was exercised.'
    'No generated coverage report or real SQL Server workload/version matrix.'
    'Old ENH-A04/1.0 snapshots require recapture from source plans.')
$summary.status='Passed';$summary.completedUtc=[DateTimeOffset]::UtcNow.ToString('o')
Save 'summary.json' $summary
[void](Record (Join-Path $output 'summary.json'))
Save 'artifact-manifest.json' @($manifest.Values | Sort-Object path)
[pscustomobject]@{Output=$output;Tests=$tests|Select-Object configuration,total,passed;Cli=$cli|Select-Object configuration,total;Workspace=$workspace|Select-Object configuration,total,dpi;CrashHost=$reliability|Select-Object configuration,kind,total;Artifacts=$manifest.Count} | ConvertTo-Json -Depth 5
