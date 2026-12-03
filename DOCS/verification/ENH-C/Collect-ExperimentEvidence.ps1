$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../..").Path
. (Join-Path $repository 'DOCS/verification/enhancement/ReliabilityEvidence.ps1')
$tests = @(); $crashes = @(); $builds = @()
foreach ($configuration in @('Debug','Release')) {
    $lower = $configuration.ToLowerInvariant()
    $binding = Get-Content -LiteralPath "$PSScriptRoot/binding-$lower.json" -Raw | ConvertFrom-Json
    Assert-ReliabilityBinding $binding $configuration
    $build = Get-Content -LiteralPath "$PSScriptRoot/build-$lower.txt" -Raw
    if ($build -notmatch '0 个警告' -or $build -notmatch '0 个错误') { throw "Build evidence failed: $configuration" }
    $builds += @{configuration=$configuration;warnings=0;errors=0}
    $trx = Join-Path $PSScriptRoot "tests-$lower/$lower.trx"
    if ((Get-Content -LiteralPath "$PSScriptRoot/test-$lower.txt" -Raw) -notmatch '已通过!') { throw "Latest test run did not complete successfully: $configuration" }
    $settings = [Xml.XmlReaderSettings]::new(); $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit; $settings.XmlResolver = $null
    $reader = [Xml.XmlReader]::Create($trx, $settings)
    $counters = $null
    try {
        while ($reader.Read()) {
            if ($reader.NodeType -eq [Xml.XmlNodeType]::Element -and $reader.LocalName -eq 'Counters') {
                $counters = @{total=[int]$reader.GetAttribute('total');passed=[int]$reader.GetAttribute('passed');failed=[int]$reader.GetAttribute('failed');notExecuted=[int]$reader.GetAttribute('notExecuted')}
                break
            }
        }
    } finally { $reader.Dispose() }
    if ($null -eq $counters -or $counters.total -ne $counters.passed -or $counters.failed -ne 0 -or $counters.notExecuted -ne 0) { throw "Test evidence failed: $configuration" }
    $tests += @{configuration=$configuration;counters=$counters;trxSha256=(Get-FileHash -LiteralPath $trx).Hash;binding=$binding}
    $line = Get-Content -LiteralPath "$PSScriptRoot/crash-$lower.txt" | Where-Object { $_ -match '^Evidence: ' } | Select-Object -Last 1
    if (-not $line) { throw "Crash evidence absent: $configuration" }
    $crashDirectory = $line.Substring('Evidence: '.Length)
    $crash = Get-Content -LiteralPath (Join-Path $crashDirectory 'crash-acceptance.json') -Raw | ConvertFrom-Json
    Assert-ReliabilityBinding $crash.binding $configuration
    if ($crash.cases.Count -ne 5 -or @($crash.cases | Where-Object status -ne Passed).Count) { throw "Crash evidence failed: $configuration" }
    $crashes += @{configuration=$configuration;passed=5;artifact=[IO.Path]::GetRelativePath($repository,(Join-Path $crashDirectory 'crash-acceptance.json'));cases=$crash.cases}
}
$live = @()
foreach ($entry in @(@{path='live-sql2019';configuration='Debug'},@{path='live-release';configuration='Release'})) {
    $result = Get-Content -LiteralPath "$PSScriptRoot/$($entry.path)/summary.json" -Raw | ConvertFrom-Json
    $started = Get-Content -LiteralPath "$PSScriptRoot/$($entry.path)/run-started.json" -Raw | ConvertFrom-Json
    if ($result.RunId -ne $started.runId -or $started.probeSha256 -ne (Get-FileHash -LiteralPath "$PSScriptRoot/ExperimentProbe.cs.txt").Hash) { throw 'Live evidence is stale.' }
    $application = Join-Path $repository "src/SqlXmlAnalyzer.Application/bin/$($entry.configuration)/net8.0/SqlXmlAnalyzer.Application.dll"
    if (-not $result.Passed -or -not $result.DatabaseRemoved -or $result.Cases.Count -lt 21 -or @($result.Cases | Where-Object { -not $_.Passed }).Count -or $result.ApplicationSha256 -ne (Get-FileHash $application).Hash) { throw "Live evidence failed: $($entry.path)" }
    $report = Get-Content -LiteralPath "$PSScriptRoot/$($entry.path)/debug-report.json" -Raw | ConvertFrom-Json
    $live += @{configuration=$entry.configuration;engineVersion=$report.Definition.Target.EngineVersion;cases=$result.Cases;artifact="$($entry.path)/summary.json";applicationSha256=$result.ApplicationSha256;databaseRemoved=$result.DatabaseRemoved}
}
$ui = Get-Content -LiteralPath "$PSScriptRoot/ui/summary.json" -Raw | ConvertFrom-Json
if (-not $ui.Passed -or $ui.BindingErrors -ne 0 -or $ui.AssemblySha256 -ne (Get-FileHash (Join-Path $repository 'bin/Debug/net8.0-windows/SqlXmlAnalyzer.dll')).Hash) { throw 'UI evidence failed.' }
$releaseLog = Get-Content -LiteralPath "$PSScriptRoot/live-release-run.txt" -Raw
if ($releaseLog -match '\[(DEBUG|WARN|INFO|VERBOSE)\]') { throw 'Release log level policy failed.' }
$summary = [ordered]@{
    schemaVersion=1;task='ENH-C01-C05';gate='G4';status='Passed in tested scope';completedUtc=[DateTimeOffset]::UtcNow.ToString('o')
    scope='Windows x64; isolated SQL Server 2019/2025 LocalDB; WPF rendering; not production or physical-network acceptance'
    builds=$builds;unitTests=$tests;newExperimentTests=62;live=$live;crashes=$crashes;ui=$ui;releaseLogPolicy='Error/Critical only'
    limitations=@('SQL Server 2022 and remote TLS not exercised','Connection failures injected by KILL, not physical network loss','DPI/accessibility and manual UI click acceptance not performed','Raw archives and TRX stay local and are gitignored')
}
$summary | ConvertTo-Json -Depth 14 | Set-Content -LiteralPath "$PSScriptRoot/summary.json" -Encoding utf8
Write-Host "G4 evidence verified: $PSScriptRoot/summary.json"
