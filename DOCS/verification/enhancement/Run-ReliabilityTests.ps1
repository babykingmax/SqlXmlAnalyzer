#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReliabilityEvidence.ps1')
$lower = $Configuration.ToLowerInvariant()
$testDirectory = Join-Path $reliabilityRoot ".tmp.enh-g1-final-$lower"
$runId = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + [guid]::NewGuid().ToString('N')
$runDirectory = Join-Path $testDirectory $runId
[void][IO.Directory]::CreateDirectory($runDirectory)
$buildLog = Join-Path $runDirectory 'build.txt'
$testLog = Join-Path $runDirectory 'test.txt'
@{runId=$runId} | ConvertTo-Json | Set-Content (Join-Path $runDirectory 'started.json') -Encoding utf8
[IO.File]::Move((Join-Path $runDirectory 'started.json'), (Join-Path $testDirectory 'test-started.json'), $true)
$sourcesBefore = (Get-ReliabilitySources | ConvertTo-Json -Depth 4 -Compress)
& dotnet build (Join-Path $reliabilityRoot 'SqlXmlAnalyzer.sln') -c $Configuration -t:Rebuild -warnaserror -m:1 *> $buildLog
if ($LASTEXITCODE -ne 0) { throw "Build failed: $buildLog" }
if ($sourcesBefore -ne (Get-ReliabilitySources | ConvertTo-Json -Depth 4 -Compress)) { throw 'Source changed during build.' }
$binding = Get-ReliabilityBinding $Configuration
& dotnet test (Join-Path $reliabilityRoot 'SqlXmlAnalyzer.Tests/SqlXmlAnalyzer.Tests.csproj') -c $Configuration --no-build --logger "trx;LogFileName=$lower.trx" --results-directory $runDirectory *> $testLog
$testExitCode = $LASTEXITCODE
Assert-ReliabilityBinding $binding $Configuration
$trx = Join-Path $runDirectory "$lower.trx"
if (-not (Test-Path -LiteralPath $trx)) { throw 'This run produced no TRX; a previous run cannot be reused.' }
@{schemaVersion=2;runId=$runId;binding=$binding;buildExitCode=0;testExitCode=$testExitCode
    trxSha256=(Get-FileHash -LiteralPath $trx).Hash
    buildLogSha256=(Get-FileHash -LiteralPath $buildLog).Hash;testLogSha256=(Get-FileHash -LiteralPath $testLog).Hash} |
    ConvertTo-Json -Depth 10 | Set-Content -LiteralPath (Join-Path $runDirectory 'test-evidence.json') -Encoding utf8
if ($testExitCode -ne 0) { throw "Tests failed: $testLog" }
Write-Host "$Configuration build and tests passed with immutable input binding."
