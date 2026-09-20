param([Parameter(Mandatory)][string]$DebugCrashEvidence, [Parameter(Mandatory)][string]$ReleaseCrashEvidence)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../../..").Path
function Read-TestCounters([string]$Path) {
    $reader = [System.Xml.XmlReader]::Create($Path)
    try {
        while ($reader.Read()) {
            if ($reader.LocalName -eq 'Counters') {
                $counts = [ordered]@{}
                foreach ($name in @('total','executed','passed','failed','notExecuted')) { $counts[$name] = [int]$reader.GetAttribute($name) }
                if ($counts.total -le 0 -or $counts.executed -ne $counts.total -or $counts.failed -ne 0 -or $counts.total -ne $counts.passed -or $counts.notExecuted -ne 0) { throw "Tests did not all pass: $Path" }
                return $counts
            }
        }
        throw "TRX has no counters: $Path"
    } finally { $reader.Dispose() }
}
$tests = foreach ($configuration in @('Debug','Release')) {
    $folder = $configuration.ToLowerInvariant()
    $build = Get-Content -LiteralPath (Join-Path $PSScriptRoot "build-$folder.txt") -Raw
    if ($build -notmatch '(?m)^\s*0 (个警告|Warning\(s\))\s*$' -or $build -notmatch '(?m)^\s*0 (个错误|Error\(s\))\s*$') { throw "Build evidence is not clean: $configuration" }
    $trx = Join-Path $PSScriptRoot "tests-$folder/verified.trx"
    [ordered]@{ configuration=$configuration; counts=(Read-TestCounters $trx); trxSha256=(Get-FileHash -LiteralPath $trx).Hash
        testAssemblySha256=(Get-FileHash -LiteralPath (Join-Path $repository "SqlXmlAnalyzer.Tests/bin/$configuration/net8.0-windows/SqlXmlAnalyzer.Tests.dll")).Hash }
}
$databases = foreach ($engine in @('sql2019','sql2025')) {
    $summary = Get-Content -LiteralPath (Join-Path $PSScriptRoot "live-$engine/summary.json") -Raw | ConvertFrom-Json
    if (!$summary.Passed -or !$summary.DatabaseRemoved -or @($summary.Cases | Where-Object { !$_.Passed }).Count -ne 0) { throw "Database acceptance failed: $engine" }
    $configuration = if ($engine -eq 'sql2019') { 'Debug' } else { 'Release' }
    if ($summary.ApplicationSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repository "src/SqlXmlAnalyzer.Application/bin/$configuration/net8.0/SqlXmlAnalyzer.Application.dll")).Hash) { throw 'Database evidence binary mismatch' }
    [ordered]@{ engine=$engine; cases=$summary.Cases.Count; passed=$summary.Passed; databaseRemoved=$summary.DatabaseRemoved; applicationSha256=$summary.ApplicationSha256 }
}
$ui = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'ui/summary.json') -Raw | ConvertFrom-Json
if (!$ui.Passed -or $ui.BindingErrors -ne 0 -or $ui.AssemblySha256 -ne (Get-FileHash -LiteralPath (Join-Path $repository 'bin/Debug/net8.0-windows/SqlXmlAnalyzer.dll')).Hash) { throw 'UI evidence failed or binary changed' }
$crashes = foreach ($path in @($DebugCrashEvidence,$ReleaseCrashEvidence)) {
    $summary = Get-Content -LiteralPath (Join-Path $path 'crash-acceptance.json') -Raw | ConvertFrom-Json
    if ($summary.cases.Count -ne 5 -or @($summary.cases | Where-Object status -ne 'Passed').Count -ne 0) { throw "Crash acceptance failed: $path" }
    if ($summary.hostSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repository "src/SqlXmlAnalyzer.CrashHost/bin/$($summary.configuration)/net8.0/SqlXmlAnalyzer.CrashHost.dll")).Hash) { throw 'Crash host evidence mismatch' }
    if ($summary.probeSha256 -ne (Get-FileHash -LiteralPath (Join-Path $repository "src/SqlXmlAnalyzer.CrashProbe/bin/$($summary.configuration)/net8.0-windows/SqlXmlAnalyzer.CrashProbe.dll")).Hash) { throw 'Crash probe evidence mismatch' }
    [ordered]@{ configuration=$summary.configuration; cases=5; evidence=$path; hostSha256=$summary.hostSha256; probeSha256=$summary.probeSha256 }
}
$sourceFiles = @('ViewModels/ExperimentViewModel.cs','Views/ExperimentWindow.xaml','Views/ExperimentWindow.xaml.cs',
    'DOCS/verification/ENH-C/ExperimentProbe.cs.txt','DOCS/verification/ENH-C/Run-ExperimentProbe.ps1',
    'DOCS/verification/ENH-C/ExperimentUiProbe.cs.txt','DOCS/verification/ENH-C/Run-ExperimentUiProbe.ps1',
    'DOCS/verification/ENH-C/review-hardening/Collect-Evidence.ps1')
foreach ($directory in @('src/SqlXmlAnalyzer.Application/Experiments','SqlXmlAnalyzer.Tests/Experiments')) {
    $sourceFiles += Get-ChildItem -LiteralPath (Join-Path $repository $directory) -Filter '*.cs' -File | ForEach-Object { "$directory/$($_.Name)" }
}
$sources = foreach ($path in $sourceFiles) { [ordered]@{path=$path; sha256=(Get-FileHash -LiteralPath (Join-Path $repository $path)).Hash} }
[ordered]@{ task='ENH-C review hardening'; completedUtc=[DateTimeOffset]::UtcNow.ToString('o'); fixedFindings=5; addedUnitCases=35
    scope='Windows x64; isolated LocalDB 2019/2025; cleanup edge cases injected in unit tests; no physical network or manual DPI acceptance'
    builds=@(@{configuration='Debug';warnings=0;errors=0},@{configuration='Release';warnings=0;errors=0})
    tests=$tests; databases=$databases; ui=$ui; crashes=$crashes; sources=$sources
} | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'summary.json') -Encoding utf8
