param(
    [string]$TestDirectory = "$PSScriptRoot/hardening-20260920",
    [Parameter(Mandatory)][string]$DebugCrashDirectory,
    [Parameter(Mandatory)][string]$ReleaseCrashDirectory
)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../..").Path
. (Join-Path $repository 'DOCS/verification/enhancement/ReliabilityEvidence.ps1')
$runs = @()
foreach ($configuration in @('Debug', 'Release')) {
    $lower = $configuration.ToLowerInvariant()
    $trxPath = Join-Path $TestDirectory "$lower.trx"
    [xml]$trx = Get-Content -LiteralPath $trxPath -Raw
    $counts = $trx.TestRun.ResultSummary.Counters
    $regressions = @($trx.TestRun.Results.UnitTestResult | Where-Object testName -like 'SqlXmlAnalyzer.Tests.Collection.CollectionHardeningTests.*')
    if ([int]$counts.failed -ne 0 -or [int]$counts.passed -ne 3472 -or [int]$counts.executed -ne 3472 -or $regressions.Count -ne 20 -or
        @($regressions | Where-Object outcome -ne 'Passed').Count) { throw "Incomplete tests: $configuration" }
    $build = Get-Content -LiteralPath (Join-Path $TestDirectory "build-$lower.txt") -Raw
    if ($build -notmatch '(0 个警告|0 Warning\(s\))' -or $build -notmatch '(0 个错误|0 Error\(s\))') { throw "Build not clean: $configuration" }
    $crashDirectory = if ($configuration -eq 'Debug') { $DebugCrashDirectory } else { $ReleaseCrashDirectory }
    $crashPath = Join-Path $crashDirectory 'crash-acceptance.json'
    $crash = Get-Content -LiteralPath $crashPath -Raw | ConvertFrom-Json
    Assert-ReliabilityBinding $crash.binding $configuration
    if (@($crash.cases).Count -ne 5 -or @($crash.cases | Where-Object status -ne 'Passed').Count) { throw "Crash tests incomplete: $configuration" }
    $runs += @{
        configuration = $configuration; passed = [int]$counts.passed; failed = [int]$counts.failed
        collectionTests = @($trx.TestRun.Results.UnitTestResult | Where-Object testName -like 'SqlXmlAnalyzer.Tests.Collection.*').Count
        newRegressionTests = $regressions.Count; buildWarnings = 0; buildErrors = 0
        started = [string]$trx.TestRun.Times.start; finished = [string]$trx.TestRun.Times.finish
        trxSha256 = (Get-FileHash -LiteralPath $trxPath).Hash; binding = $crash.binding
        crashPassed = 5; crashEvidence = [IO.Path]::GetRelativePath($repository, (Resolve-Path $crashPath).Path)
        crashEvidenceSha256 = (Get-FileHash -LiteralPath $crashPath).Hash
    }
}
$application = Join-Path $repository 'src/SqlXmlAnalyzer.Application/bin/Release/net8.0/SqlXmlAnalyzer.Application.dll'
$applicationHash = (Get-FileHash -LiteralPath $application).Hash
foreach ($version in @('sql2019', 'sql2025')) {
    $lines = Get-Content -LiteralPath (Join-Path $TestDirectory "histogram-$version.txt")
    if (@($lines | Where-Object { $_ -match '\|PASS$' }).Count -ne 18 -or $lines[-1] -notlike "*SHA256=$applicationHash") {
        throw "Histogram verification is incomplete or stale: $version"
    }
}
$live = Get-Content -LiteralPath (Join-Path $TestDirectory 'live-sql2025.json') -Raw | ConvertFrom-Json
if ($live.ArchiveValidation -ne 'Passed' -or $live.AssemblySha256 -ne $applicationHash -or !$live.CatalogComplete) {
    throw 'Live SQL capture validation is incomplete or stale.'
}
$artifacts = @(Get-ChildItem -LiteralPath $TestDirectory -File | Where-Object Name -ne 'summary.json' | ForEach-Object {
    @{path=$_.Name; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash; bytes=$_.Length}
})
$screenshots = @(Get-ChildItem -LiteralPath (Join-Path $TestDirectory 'ui') -File -Filter '*.png')
if ($screenshots.Count -ne 4) { throw 'UI rendering evidence is incomplete.' }
$artifacts += @($screenshots | ForEach-Object { @{path='ui/' + $_.Name; sha256=(Get-FileHash -LiteralPath $_.FullName).Hash; bytes=$_.Length} })
@{
    schemaVersion=1; collectedUtc=[DateTimeOffset]::UtcNow.ToString('o'); sourceCommit=(git -C $repository rev-parse HEAD)
    scope='ENH-B review fixes'; fixedFindings=4; newRegressionTests=20; runs=$runs
    histogramConstantCases=@{sql2019=18;sql2025=18}; liveReadOnly=$live; artifacts=$artifacts
    gate='G3'; gateStatus='PendingExternalAcceptance'
    pending=@('SQL Server 2022 real instance', 'SQL login and restricted permissions matrix',
        '2019 business history and statistics', 'Enabled last actual plan and eviction cases',
        'Real network disconnect, timeout and server cancellation observation', 'Human keyboard/mouse and physical DPI acceptance')
} | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $TestDirectory 'summary.json') -Encoding utf8
Write-Host "Verified review-fix evidence: $TestDirectory/summary.json"
