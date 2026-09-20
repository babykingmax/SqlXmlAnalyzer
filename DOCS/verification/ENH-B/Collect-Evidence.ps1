param()
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../..").Path
. (Join-Path $repository 'DOCS/verification/enhancement/ReliabilityEvidence.ps1')
$runs = @()
foreach ($configuration in @('Debug','Release')) {
    $lower = $configuration.ToLowerInvariant()
    $path = Join-Path $PSScriptRoot "enh-b-$lower-final.trx"
    [xml]$test = Get-Content -LiteralPath $path -Raw
    $counts = $test.TestRun.ResultSummary.Counters
    if ([int]$counts.failed -ne 0 -or [int]$counts.passed -ne 3452 -or [int]$counts.executed -ne 3452) { throw "Unexpected final test results: $configuration" }
    $build = Get-Content -LiteralPath (Join-Path $PSScriptRoot "build-$lower.log") -Raw
    if ($build -notmatch '0 个警告' -or $build -notmatch '0 个错误') { throw "Build was not clean: $configuration" }
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot "build-$lower.log") -Destination (Join-Path $PSScriptRoot "build-$lower.txt")
    $runs += @{
        configuration = $configuration; total = [int]$counts.total; passed = [int]$counts.passed; failed = [int]$counts.failed
        startedUtc = [string]$test.TestRun.Times.start; finishedUtc = [string]$test.TestRun.Times.finish
        trxPath = [IO.Path]::GetFileName($path); trxSha256 = (Get-FileHash -LiteralPath $path).Hash
        buildWarnings = 0; buildErrors = 0; bindingAtCollection = Get-ReliabilityBinding $configuration
    }
}
$crashPaths = @(
    'DOCS/verification/enhancement/G1/20260919T101850757Z-Debug/crash-acceptance.json',
    'DOCS/verification/enhancement/G1/20260919T101855522Z-Release/crash-acceptance.json'
)
$crashes = @()
foreach ($relative in $crashPaths) {
    $crash = Get-Content -LiteralPath (Join-Path $repository $relative) -Raw | ConvertFrom-Json
    Assert-ReliabilityBinding $crash.binding $crash.binding.configuration
    if (@($crash.cases).Count -ne 5 -or @($crash.cases | Where-Object status -ne 'Passed').Count) { throw 'Crash acceptance incomplete' }
    $crashes += @{ path = $relative; configuration = $crash.binding.configuration; passed = 5; sha256 = (Get-FileHash -LiteralPath (Join-Path $repository $relative)).Hash }
}
$live = @('live-sql2019.json','live-sql2025.json') | ForEach-Object { Get-Content -LiteralPath (Join-Path $PSScriptRoot $_) -Raw | ConvertFrom-Json }
$artifacts = Get-ChildItem -LiteralPath $PSScriptRoot -File | Where-Object { $_.Extension -in '.ps1','.txt','.json' -and $_.Name -ne 'summary.json' } | ForEach-Object {
    @{path = $_.Name; bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash}
}
$artifacts += @(Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'ui') -File -Filter '*.png' | ForEach-Object {
    @{path = 'ui/' + $_.Name; bytes = $_.Length; sha256 = (Get-FileHash -LiteralPath $_.FullName).Hash}
})
@{
    schemaVersion = 1; collectedUtc = [DateTimeOffset]::UtcNow.ToString('o'); sourceCommit = (git -C $repository rev-parse HEAD)
    gate = 'G3'; gateStatus = 'PendingExternalAcceptance'; implementation = 'B01-B05 implemented'; newTests = 42
    buildsAndTests = $runs; crashes = $crashes; liveReadOnly = @($live); artifacts = @($artifacts)
    pending = @('SQL Server 2022 real instance', 'SQL login and restricted permissions matrix', '2019 business history and statistics',
        'Enabled last actual plan and eviction cases', 'Real network disconnect, command timeout and server cancellation observation', 'Human keyboard/mouse and physical DPI acceptance')
} | ConvertTo-Json -Depth 15 | Set-Content -LiteralPath (Join-Path $PSScriptRoot 'summary.json') -Encoding utf8
Write-Host "Evidence summary: $PSScriptRoot/summary.json"
