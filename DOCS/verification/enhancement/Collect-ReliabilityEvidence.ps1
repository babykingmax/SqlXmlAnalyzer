#requires -Version 7.0
[CmdletBinding()]
param([string]$OutputDirectory = 'G1/reliability-final')
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
. (Join-Path $PSScriptRoot 'ReliabilityEvidence.ps1')
$output = Join-Path $PSScriptRoot $OutputDirectory
[void][IO.Directory]::CreateDirectory($output)
$private = Join-Path $env:LOCALAPPDATA 'SqlXmlAnalyzer/reliability-acceptance/final-test-reports'
[void][IO.Directory]::CreateDirectory($private)
function Save-Json($Name, $Value) { $Value | ConvertTo-Json -Depth 12 | Set-Content (Join-Path $output $Name) -Encoding utf8 }
$inputs = @(Get-ReliabilitySources)
Save-Json 'source-inputs.json' $inputs
$tests = @(); $binaries = @(); $acceptance = @()
foreach($configuration in @('Debug','Release')) {
    $lower = $configuration.ToLowerInvariant()
    $testRoot = Join-Path $root ".tmp.enh-g1-final-$lower"
    $testRun = Resolve-ReliabilityTestRun $testRoot $configuration
    $runDirectory = $testRun.runDirectory
    $trx = $testRun.trx
    $sourceHash = (Get-FileHash -LiteralPath $trx -Algorithm SHA256).Hash
    $testEvidence = $testRun.evidence
    Assert-ReliabilityBinding $testEvidence.binding $configuration
    if ($testEvidence.buildExitCode -ne 0 -or $testEvidence.testExitCode -ne 0 -or $testEvidence.trxSha256 -ne $sourceHash -or
        $testEvidence.buildLogSha256 -ne (Get-FileHash -LiteralPath (Join-Path $runDirectory 'build.txt')).Hash -or
        $testEvidence.testLogSha256 -ne (Get-FileHash -LiteralPath (Join-Path $runDirectory 'test.txt')).Hash) { throw 'Build/test evidence changed or failed.' }
    $packed = Join-Path $private ($lower + '-' + $sourceHash.Substring(0,16) + '.trx.gz')
    if (-not (Test-Path -LiteralPath $packed)) {
        $input = [IO.File]::OpenRead($trx)
        $file = [IO.File]::Create($packed)
        $gzip = [IO.Compression.GZipStream]::new($file, [IO.Compression.CompressionLevel]::Optimal)
        try {$input.CopyTo($gzip)} finally {$gzip.Dispose();$file.Dispose();$input.Dispose()}
    }
    $settings = [Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $reader = [Xml.XmlReader]::Create($trx,$settings)
    $index = [Collections.Generic.List[object]]::new()
    $counts = @{}
    try {
        while($reader.Read()) {
            if($reader.NodeType -ne [Xml.XmlNodeType]::Element){continue}
            if($reader.LocalName -eq 'UnitTestResult') {
                # Arguments may include SQL fixture values. The public index contains method names only.
                $index.Add(@{testId=$reader.GetAttribute('testId');method=$reader.GetAttribute('testName').Split('(')[0];outcome=$reader.GetAttribute('outcome');duration=$reader.GetAttribute('duration')})
            } elseif($reader.LocalName -eq 'Counters') {
                while($reader.MoveToNextAttribute()) {$counts[$reader.Name]=[int]$reader.Value}
            }
        }
    } finally {$reader.Dispose()}
    if ($index.Count -ne $counts.total) { throw 'TRX result index and counters disagree.' }
    Save-Json "$lower-test-index.json" $index.ToArray()
    Copy-Item -LiteralPath (Join-Path $runDirectory 'build.txt') -Destination (Join-Path $output "$lower-build.txt")
    Copy-Item -LiteralPath (Join-Path $runDirectory 'test.txt') -Destination (Join-Path $output "$lower-test.txt")
    $tests += @{configuration=$configuration;binding=$testEvidence.binding;counters=$counts;rawTrxSha256=$sourceHash;privateGzip=$packed;gzipSha256=(Get-FileHash $packed).Hash}
    foreach($relative in @("SqlXmlAnalyzer.Tests/bin/$configuration/net8.0-windows/SqlXmlAnalyzer.Tests.dll",
        "SqlXmlAnalyzer.Tests/bin/$configuration/net8.0-windows/SqlXmlAnalyzer.Core.dll",
        "src/SqlXmlAnalyzer.CrashHost/bin/$configuration/net8.0/SqlXmlAnalyzer.CrashHost.dll",
        "src/SqlXmlAnalyzer.CrashHost/bin/$configuration/net8.0/SqlXmlAnalyzer.Core.dll",
        "src/SqlXmlAnalyzer.CrashProbe/bin/$configuration/net8.0-windows/SqlXmlAnalyzer.CrashProbe.dll")) {
        $binaries += @{path=$relative;sha256=(Get-FileHash -LiteralPath (Join-Path $root $relative)).Hash}
    }
    foreach($kind in @('crash','host','dependency','publish','review','evidence','layout','boundary','hardening')) {
        $latest = Get-ChildItem -LiteralPath (Join-Path $PSScriptRoot 'G1') -Directory |
            Where-Object { $_.Name.EndsWith('-'+$configuration) -and ((Test-Path -LiteralPath (Join-Path $_.FullName "$kind-acceptance.json")) -or
                (Test-Path -LiteralPath (Join-Path $_.FullName "$kind-started.json"))) } |
            Sort-Object Name -Descending | Select-Object -First 1
        if($null -eq $latest){throw "Missing $configuration $kind evidence"}
        $path = Join-Path $latest.FullName "$kind-acceptance.json"
        $data = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json
        Assert-ReliabilityBinding $data.binding $configuration
        if ($data.cases.Count -lt 1) { throw 'Empty acceptance results cannot pass.' }
        if ($kind -eq 'boundary') {
            $required = @('low-memory','production-wpf-startup','production-wpf-recovery','external-capture-hang')
            if ($data.cases.Count -ne $required.Count -or @($required | Where-Object { $_ -notin $data.cases.mode }).Count) {
                throw 'G1 requires every boundary scenario; a partial run cannot pass.'
            }
        }
        if ($kind -eq 'hardening') {
            $required = @('fatal-blocked-stderr','fatal-stop-hang','locked-exception-trace','promoted-fatal')
            if ($data.cases.Count -ne $required.Count -or @($required | Where-Object { $_ -notin $data.cases.mode }).Count) {
                throw 'Every hardening regression is required; a partial run cannot pass.'
            }
        }
        $acceptance += @{configuration=$configuration;kind=$kind;path=('G1/'+$latest.Name+"/$kind-acceptance.json");sha256=(Get-FileHash $path).Hash
            total=$data.cases.Count;passed=@($data.cases|Where-Object status -eq 'Passed').Count}
    }
}
Save-Json 'binary-manifest.json' $binaries
$summary = @{schemaVersion=2;task='ENH-F02/F03/F04/F05/F06 reliability acceptance';createdUtc=[DateTimeOffset]::UtcNow.ToString('o')
    sourceCommit=(git -C $root rev-parse HEAD);workingTreeChangesIncluded=$true;sourceInputCount=$inputs.Count
    sourceManifestSha256=(Get-FileHash (Join-Path $output 'source-inputs.json')).Hash;sdk=(dotnet --version)
    platform=[Environment]::OSVersion.VersionString;architecture=[Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString()
    tests=$tests;acceptance=$acceptance;coverageGenerated=$false;newDatabaseMatrixExecuted=$false;physicalWpfInteractionExecuted=$false;automatedProductionWpfRecoveryExecuted=$true;distributionApproved=$false
    note='Automated evidence. G1 gate and remaining matrix gaps are decided in the linked acceptance report; no raw dumps/stacks are committed.'}
Save-Json 'summary.json' $summary
$artifacts = @(Get-ChildItem -LiteralPath $output -File | Where-Object Name -ne 'artifact-manifest.json' | ForEach-Object {@{name=$_.Name;bytes=$_.Length;sha256=(Get-FileHash -LiteralPath $_.FullName).Hash}})
Save-Json 'artifact-manifest.json' $artifacts
Write-Host "Evidence: $output"
if(@($tests | Where-Object {$_.counters.passed -ne $_.counters.total -or $_.counters.total -lt 1}).Count -or @($acceptance|Where-Object {$_.passed -ne $_.total}).Count){exit 1}
exit 0
