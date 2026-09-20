#requires -Version 7.0
[CmdletBinding()]
param([Parameter(Mandatory)][string]$RunDirectory)

$ErrorActionPreference = 'Stop'
$root = (Resolve-Path -LiteralPath $RunDirectory).Path
$manifest = @(Get-Content -LiteralPath (Join-Path $root 'artifact-manifest.json') -Raw | ConvertFrom-Json)
if ($manifest.Count -eq 0) { throw 'Empty artifact manifest.' }
$paths = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
function Open-ArtifactStream([string]$Path) {
    if ($Path.EndsWith('.trx', [StringComparison]::OrdinalIgnoreCase) -and (Test-Path -LiteralPath ($Path + '.gz'))) {
        return [IO.Compression.GZipStream]::new([IO.File]::OpenRead($Path + '.gz'), [IO.Compression.CompressionMode]::Decompress)
    }
    return [IO.File]::OpenRead($Path)
}
foreach ($entry in $manifest) {
    $path = [IO.Path]::GetFullPath((Join-Path $root $entry.path))
    if (-not $path.StartsWith($root + [IO.Path]::DirectorySeparatorChar, [StringComparison]::OrdinalIgnoreCase) -or
        -not $paths.Add($entry.path)) { throw "Invalid or duplicate artifact path: $($entry.path)" }
    $stream = Open-ArtifactStream $path
    $hash = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    $bytes = 0L
    $buffer = [byte[]]::new(65536)
    try {
        while (($read = $stream.Read($buffer, 0, $buffer.Length)) -gt 0) {
            $bytes += $read
            if ($bytes -gt $entry.bytes) { throw "Artifact exceeded declared size: $($entry.path)" }
            $hash.AppendData($buffer, 0, $read)
        }
        $actualHash = [Convert]::ToHexString($hash.GetHashAndReset())
    } finally { $stream.Dispose(); $hash.Dispose() }
    if ($bytes -ne $entry.bytes -or $actualHash -ne $entry.sha256) {
        throw "Artifact integrity failure: $($entry.path)"
    }
}
foreach ($required in @('summary.json', 'commands.json', 'input-manifest.json', 'configuration-manifest.json',
    'compatibility-manifest.json', 'fixture-manifest.json', 'binary-manifest.json', 'test-output/baseline.trx',
    'cli-results.json', 'input-drift.json', 'input-path-drift.json', 'test-nonpassed.json')) {
    if (-not $paths.Contains($required)) { throw "Missing required artifact: $required" }
}
$summary = Get-Content -LiteralPath (Join-Path $root 'summary.json') -Raw | ConvertFrom-Json
if ($summary.step -ne 'G0' -or $summary.configuration -notin @('Debug', 'Release') -or
    $summary.head -notmatch '^[0-9a-f]{40}$' -or
    $summary.restoreExitCode -ne 0 -or $summary.buildExitCode -ne 0 -or $summary.testExitCode -ne 0 -or
    $summary.buildWarnings -ne 0 -or $summary.buildErrors -ne 0 -or
    $summary.testCounters.total -le 0 -or $summary.testCounters.passed -ne $summary.testCounters.total -or
    $summary.inputDriftCount -ne 0 -or $summary.inputPathDriftCount -ne 0 -or
    -not $summary.headUnchanged -or -not $summary.indexUnchanged) { throw 'G0 summary did not pass.' }

$commands = @(Get-Content -LiteralPath (Join-Path $root 'commands.json') -Raw | ConvertFrom-Json)
if (@($commands | Where-Object { $_.name -notlike 'cli-*' -and $_.exitCode -ne 0 }).Count) { throw 'Metadata/build/test command failed.' }
foreach ($command in $commands) {
    if (-not $paths.Contains($command.stdout) -or -not $paths.Contains($command.stderr)) { throw 'Missing command output.' }
}
$cli = @(Get-Content -LiteralPath (Join-Path $root 'cli-results.json') -Raw | ConvertFrom-Json)
if ($cli.Count -ne 5 -or @($cli | Where-Object { -not $_.passed }).Count) { throw 'CLI baseline did not pass.' }
foreach ($case in $cli) {
    $command = @($commands | Where-Object name -eq "cli-$($case.case)")
    if ($command.Count -ne 1 -or $command[0].exitCode -ne $case.expectedExitCode) { throw 'CLI exit evidence mismatch.' }
    if ($case.jsonRequired) {
        $json = Get-Content -LiteralPath (Join-Path $root $command[0].stdout) -Raw
        if ([string]::IsNullOrWhiteSpace($json)) { throw 'Empty CLI JSON.' }
        $null = ConvertFrom-Json -InputObject $json -ErrorAction Stop
    }
}
foreach ($name in @('input-drift.json', 'input-path-drift.json', 'test-nonpassed.json')) {
    if (@(Get-Content -LiteralPath (Join-Path $root $name) -Raw | ConvertFrom-Json).Count) { throw "Nonempty $name" }
}
$fixtures = @(Get-Content -LiteralPath (Join-Path $root 'compatibility-manifest.json') -Raw | ConvertFrom-Json)
foreach ($name in @('plan.sqlplan', 'session-v2.0.pesession', 'session-v2.1-before.pesession',
    'configuration-legacy.json', 'configuration-imp01.json', 'cli-read-before.json', 'cli-scan-before.json',
    'cli-refactor-before.json', 'report-imp22-before.json', 'rules-before.json')) {
    $fixture = @($fixtures | Where-Object path -eq "SqlXmlAnalyzer.Tests/TestData/Compatibility/$name")
    if ($fixture.Count -ne 1 -or -not $fixture[0].exists) { throw "Missing compatibility fixture: $name" }
    $snapshot = "snapshots/$($fixture[0].path).snapshot"
    if (-not $paths.Contains($snapshot) -or
        (Get-FileHash -LiteralPath (Join-Path $root $snapshot) -Algorithm SHA256).Hash -ne $fixture[0].sha256) {
        throw "Fixture snapshot mismatch: $name"
    }
}

# Prohibit DTD and external resolution when reading persisted XML evidence.
$settings = [System.Xml.XmlReaderSettings]::new()
$settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
$settings.XmlResolver = $null
$trxStream = Open-ArtifactStream (Join-Path $root 'test-output/baseline.trx')
$reader = [System.Xml.XmlReader]::Create($trxStream, $settings)
try {
    $trx = [System.Xml.XmlDocument]::new()
    $trx.XmlResolver = $null
    $trx.Load($reader)
} finally { $reader.Dispose(); $trxStream.Dispose() }
$counters = $trx.SelectSingleNode('//*[local-name()="Counters"]')
if ([int]$counters.total -ne $summary.testCounters.total -or [int]$counters.passed -ne [int]$counters.total) {
    throw 'TRX counters do not match the summary.'
}
$results = @($trx.SelectNodes('//*[local-name()="UnitTestResult"]'))
if ($results.Count -ne [int]$counters.total -or @($results | Where-Object outcome -ne 'Passed').Count) {
    throw 'TRX results did not all pass.'
}
$groups = @('SqlXmlAnalyzer.Tests.Compatibility.', 'SqlXmlAnalyzer.Tests.Diagnostics.DiagnosticLoggingTests.')
$counts = @{}
foreach ($group in $groups) {
    $count = @($results | Where-Object { $_.testName.StartsWith($group, [StringComparison]::Ordinal) }).Count
    if ($count -eq 0) { throw "Required existing test group absent: $group" }
    $counts[$group] = $count
}
[pscustomobject]@{ runId = $summary.runId; configuration = $summary.configuration; head = $summary.head
    artifactsVerified = $manifest.Count; totalPassed = [int]$counters.passed; cliPassed = $cli.Count
    existingTestGroups = $counts; result = 'Passed' } | ConvertTo-Json -Depth 5
