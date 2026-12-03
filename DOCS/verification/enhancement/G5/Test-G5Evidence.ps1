#requires -Version 7.4
param([Parameter(Mandatory)][string]$Case,[Parameter(Mandatory)][string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
. "$PSScriptRoot/G5Evidence.ps1"
function MustReject([scriptblock]$Action) {
    $rejected = $false
    try { & $Action | Out-Null } catch { $rejected = $true }
    if (!$rejected) { throw 'Expected evidence rejection.' }
}
[void][IO.Directory]::CreateDirectory($OutputDirectory)
$repo = Join-Path $OutputDirectory 'repository'
[void][IO.Directory]::CreateDirectory($repo)
& git -C $repo init --quiet
if ($LASTEXITCODE -ne 0) { throw 'Cannot create isolated test repository.' }
[IO.File]::WriteAllText((Join-Path $repo '.gitignore'), "bin/`n")
[IO.File]::WriteAllText((Join-Path $repo 'Source.cs'),'original')
$modes = foreach ($configuration in 'Debug','Release') {
    foreach ($target in @(
        @{Dir="bin/$configuration/net8.0-windows";Names=@('SqlXmlAnalyzer')},
        @{Dir="SqlXmlAnalyzer.CLI/bin/$configuration/net8.0";Names=@('SqlXmlAnalyzer.CLI')},
        @{Dir="SqlXmlAnalyzer.Tests/bin/$configuration/net8.0-windows";Names=@('SqlXmlAnalyzer.Tests','SqlXmlAnalyzer','SqlXmlAnalyzer.CLI')}
    )) {
        [void][IO.Directory]::CreateDirectory((Join-Path $repo $target.Dir))
        foreach ($name in $target.Names + @('SqlXmlAnalyzer.Core','SqlXmlAnalyzer.Analysis','SqlXmlAnalyzer.Application','SqlXmlAnalyzer.Refactoring')) {
            [IO.File]::WriteAllText((Join-Path $repo ($target.Dir + '/' + $name + '.dll')),'binary')
        }
    }
    @{Configuration=$configuration;Build=@{ExitCode=0;WarningsAsErrors=$true;Arguments=@('-warnaserror','-t:Rebuild')};Binaries=(Get-AcceptanceBinaries $repo $configuration)}
}
[IO.File]::WriteAllText((Join-Path $OutputDirectory 'full.trx'),'test result')
$build = Join-Path $OutputDirectory 'build.json'
Write-NewEvidenceJson $build @{SchemaVersion=1;Passed=$true;Sources=(Get-AcceptanceSources $repo);Modes=@($modes);Results=@((Get-EvidenceHash $OutputDirectory 'full.trx'))}
$context = Start-AcceptanceStage $repo $build
$child = Join-Path $OutputDirectory 'child'
[void][IO.Directory]::CreateDirectory($child)
foreach ($name in 'candidate.json','restored.json') { Write-NewEvidenceJson (Join-Path $child $name) @{Passed=$true;Identity=$name} }
Complete-AcceptanceStage $context $child @('candidate.json','restored.json')
$runDirectory = Join-Path $OutputDirectory 'run'
$pending = Join-Path $runDirectory 'pending'
[void][IO.Directory]::CreateDirectory($pending)
$completed = Join-Path $runDirectory 'completed'
if ($Case -in @('child-changed','child-missing','child-different-build')) {
    if ($Case -eq 'child-changed') { [IO.File]::AppendAllText((Join-Path $child 'candidate.json'),' ') }
    if ($Case -eq 'child-missing') { [IO.File]::Delete((Join-Path $child 'restored.json')) }
    $hash = if ($Case -eq 'child-different-build') { 'B' * 64 } else { $context.BuildSha256 }
    MustReject { Import-G5Stage $child $pending 'compatibility' $hash @('candidate.json','restored.json') }
} else {
    $records = @(Import-G5Stage $child $pending 'compatibility' $context.BuildSha256 @('candidate.json','restored.json'))
    $verification = @{Gate='G5';Passed=$true;BuildSha256=$context.BuildSha256}
    switch ($Case) {
        'source-changed' { [IO.File]::AppendAllText((Join-Path $repo 'Source.cs'),'changed') }
        'build-changed' { [IO.File]::AppendAllText($build,' ') }
        'snapshot-changed' { [IO.File]::AppendAllText((Join-Path $pending 'evidence/compatibility/candidate.json'),' ') }
        'snapshot-missing' { [IO.File]::Delete((Join-Path $pending 'evidence/compatibility/restored.json')) }
        'stage-write-failure' { [void][IO.Directory]::CreateDirectory((Join-Path $pending 'stage-evidence.json')) }
        'completed-exists' {
            [void][IO.Directory]::CreateDirectory($completed)
            [IO.File]::WriteAllText((Join-Path $completed 'sentinel'),'preserve')
        }
        'original-removed-after-import' { [IO.File]::Delete((Join-Path $child 'candidate.json')); [IO.File]::Delete((Join-Path $child 'restored.json')) }
        'success' { }
        'completed-result-changed' { }
        default { throw 'Unknown regression scenario.' }
    }
    if ($Case -in @('success','original-removed-after-import','completed-result-changed')) {
        $actual = Complete-G5Acceptance $context $runDirectory $verification $records
        if ($actual -ne $completed -or [IO.Path]::Exists($pending)) { throw 'Completion did not commit the staged directory.' }
        $null = Assert-AcceptanceStage $completed $context.BuildSha256 @('verification.json','evidence/compatibility/candidate.json','evidence/compatibility/restored.json','evidence/compatibility/stage-evidence.json')
        if ($Case -eq 'completed-result-changed') {
            [IO.File]::AppendAllText((Join-Path $completed 'evidence/compatibility/candidate.json'),' ')
            MustReject { Assert-AcceptanceStage $completed $context.BuildSha256 @('verification.json') }
        }
    } else {
        MustReject { Complete-G5Acceptance $context $runDirectory $verification $records }
        if (Test-Path -LiteralPath (Join-Path $completed 'verification.json')) { throw 'Failed G5 run exposed a final success record.' }
        if ($Case -eq 'completed-exists' -and [IO.File]::ReadAllText((Join-Path $completed 'sentinel')) -ne 'preserve') { throw 'Existing result overwritten.' }
    }
}
Write-Output "PASS: $Case"
