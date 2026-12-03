#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$OutputDirectory = 'G2/offline-final',
    [string]$ReliabilityDirectory = 'G2/reliability-final'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$repository = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../../..')).Path
. (Join-Path $PSScriptRoot 'ReliabilityEvidence.ps1')
$utf8 = [Text.UTF8Encoding]::new($false)
$verified = [Collections.Generic.Dictionary[string,object]]::new([StringComparer]::OrdinalIgnoreCase)

function Require-OfflineEvidence([bool]$Condition, [string]$Reason) {
    if (-not $Condition) { throw $Reason }
}
function Resolve-EvidenceChild([string]$Parent, [string]$Relative) {
    if ([string]::IsNullOrWhiteSpace($Relative) -or [IO.Path]::IsPathRooted($Relative)) { throw 'Evidence requires a relative path.' }
    $parentPath = [IO.Path]::GetFullPath($Parent).TrimEnd('\','/')
    $path = [IO.Path]::GetFullPath((Join-Path $parentPath $Relative))
    Require-OfflineEvidence ($path.StartsWith($parentPath + [IO.Path]::DirectorySeparatorChar,[StringComparison]::OrdinalIgnoreCase)) 'Evidence path escapes its owning directory.'
    return $path
}
function Read-EvidenceJson([string]$Path) {
    $file = Get-Item -LiteralPath $Path
    Require-OfflineEvidence (-not $file.PSIsContainer -and $file.Length -gt 0 -and $file.Length -le 32MB) 'Evidence JSON is missing, empty, or exceeds 32 MiB.'
    return Get-Content -LiteralPath $Path -Raw | ConvertFrom-Json -AsHashtable -Depth 64
}
function Get-EvidenceRecord([string]$Path, [string]$ExpectedHash = '', [long]$ExpectedBytes = -1) {
    $file = Get-Item -LiteralPath $Path
    Require-OfflineEvidence (-not $file.PSIsContainer) 'An evidence artifact must be a file.'
    $hash = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash
    if ($ExpectedHash) { Require-OfflineEvidence ($ExpectedHash -match '^[0-9a-fA-F]{64}$' -and $hash -eq $ExpectedHash) "Artifact hash changed: $($file.Name)" }
    if ($ExpectedBytes -ge 0) { Require-OfflineEvidence ($file.Length -eq $ExpectedBytes) "Artifact size changed: $($file.Name)" }
    $record = [ordered]@{path=[IO.Path]::GetRelativePath($output,$file.FullName).Replace('\','/');bytes=$file.Length;sha256=$hash}
    if ($verified.ContainsKey($file.FullName)) { Require-OfflineEvidence ($verified[$file.FullName].sha256 -eq $hash) 'An artifact changed during evidence collection.' }
    $verified[$file.FullName] = $record
    return $record
}
function Save-EvidenceJson([string]$Name, $Value) {
    $destination = Resolve-EvidenceChild $output $Name
    $temporary = Join-Path $output ('.tmp.collect-' + [guid]::NewGuid().ToString('N') + '.json')
    try {
        [IO.File]::WriteAllText($temporary, ($Value | ConvertTo-Json -Depth 40), $utf8)
        [IO.File]::Move($temporary,$destination,$true)
    } finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }
}
function Get-SourceSignature($Sources) {
    return (@($Sources | Sort-Object path | ForEach-Object { $_.path + ':' + $_.sha256 }) -join "`n")
}
function Assert-SourceManifest($Sources, $Current) {
    Require-OfflineEvidence (@($Sources).Count -eq @($Current).Count -and (Get-SourceSignature $Sources) -ceq (Get-SourceSignature $Current)) 'Source manifest no longer matches the working tree.'
}
function Resolve-LatestEvidence([string]$Gate, [string]$Configuration, [string[]]$StartedNames, [string]$AcceptanceName) {
    $gatePath = Resolve-EvidenceChild $PSScriptRoot $Gate
    $candidates = @(Get-ChildItem -LiteralPath $gatePath -Directory | Where-Object {
        $_.Name -match ('^\d{8}T\d{9}Z-' + $Configuration + '(?:-cli-[0-9a-f]{32})?$')
    } | ForEach-Object {
        $directory = $_
        $markers = @($StartedNames | ForEach-Object { Join-Path $directory.FullName $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
        $acceptancePath = Join-Path $directory.FullName $AcceptanceName
        if ($markers.Count -or (Test-Path -LiteralPath $acceptancePath -PathType Leaf)) {
            # An acceptance file without a start marker is considered, then rejected;
            # it must not disappear from selection and expose an older successful run.
            $timestamp = [DateTimeOffset]::ParseExact($directory.Name.Substring(0,19),'yyyyMMddTHHmmssfffZ',[Globalization.CultureInfo]::InvariantCulture,[Globalization.DateTimeStyles]::AssumeUniversal)
            $marker = $null
            foreach ($markerPath in $markers) {
                $data = Read-EvidenceJson $markerPath
                $started = [DateTimeOffset]$data.startedUtc
                if ($null -eq $marker -or $started -gt $marker.started) { $marker = @{path=$markerPath;data=$data;started=$started} }
                if ($started -gt $timestamp) { $timestamp = $started }
            }
            @{directory=$directory.FullName;name=$directory.Name;timestamp=$timestamp;marker=$marker;acceptancePath=$acceptancePath}
        }
    } | Sort-Object @{Expression={$_.timestamp};Descending=$true},@{Expression={$_.name};Descending=$true})
    Require-OfflineEvidence ($candidates.Count -gt 0) "No $Configuration $AcceptanceName evidence exists."
    $latest = $candidates[0]
    Require-OfflineEvidence ($null -ne $latest.marker) 'Latest acceptance run has no start marker.'
    Require-OfflineEvidence (Test-Path -LiteralPath $latest.acceptancePath -PathType Leaf) 'Latest started run has no acceptance result; older success cannot be reused.'
    return $latest
}
function Assert-RunArtifacts([string]$Directory, $Artifacts) {
    $seen = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($artifact in @($Artifacts)) {
        Require-OfflineEvidence ($seen.Add([string]$artifact.path)) 'Duplicate artifact path in run manifest.'
        $path = Resolve-EvidenceChild $Directory $artifact.path
        [void](Get-EvidenceRecord $path $artifact.sha256 $artifact.bytes)
    }
    Require-OfflineEvidence ($seen.Count -gt 0) 'Acceptance has no artifact hashes.'
    return ,$seen
}

$output = Resolve-EvidenceChild $PSScriptRoot $OutputDirectory
$reliabilityPath = Resolve-EvidenceChild $PSScriptRoot $ReliabilityDirectory
Require-OfflineEvidence ($output -ne $reliabilityPath) 'Offline evidence must not overwrite reliability evidence.'
[void][IO.Directory]::CreateDirectory($output)
$collectionId = [guid]::NewGuid().ToString('N')
$summary = [ordered]@{
    schemaVersion=1;task='ENH-A01/A02/A03/A04/A05 offline enhancement acceptance';collectionId=$collectionId
    createdUtc=[DateTimeOffset]::UtcNow.ToString('o');automatedStatus='Collecting';G2Status='PendingHumanAcceptance'
    humanKeyboardMouseSignoff=$false;multiplePhysicalDpiSignoff=$false;coverageGenerated=$false
}
# Clear a previous success before validation begins. A failed/interrupted collection
# cannot leave a successful summary with a newly started collection hidden beside it.
Save-EvidenceJson 'summary.json' $summary
try {
    $sources = @(Get-ReliabilitySources)
    Save-EvidenceJson 'source-inputs.json' $sources
    $summary.sourceManifest = Get-EvidenceRecord (Join-Path $output 'source-inputs.json')
    $summary.sourceInputCount = $sources.Count
    $summary.sourceCommit = git -C $repository rev-parse HEAD
    Require-OfflineEvidence ($LASTEXITCODE -eq 0) 'Cannot read source commit.'

    $reliabilityManifestPath = Join-Path $reliabilityPath 'artifact-manifest.json'
    $reliabilityManifest = @(Read-EvidenceJson $reliabilityManifestPath)
    $manifestNames = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    foreach ($artifact in $reliabilityManifest) {
        Require-OfflineEvidence ($manifestNames.Add([string]$artifact.name)) 'Duplicate reliability artifact name.'
        [void](Get-EvidenceRecord (Resolve-EvidenceChild $reliabilityPath $artifact.name) $artifact.sha256 $artifact.bytes)
    }
    foreach ($name in @('summary.json','source-inputs.json','binary-manifest.json','debug-build.txt','debug-test.txt','debug-test-index.json','release-build.txt','release-test.txt','release-test-index.json')) {
        Require-OfflineEvidence ($manifestNames.Contains($name)) "Reliability manifest is missing $name."
    }
    $reliability = Read-EvidenceJson (Join-Path $reliabilityPath 'summary.json')
    Require-OfflineEvidence ($reliability.schemaVersion -eq 2 -and $reliability.sourceCommit -eq $summary.sourceCommit) 'Reliability evidence has a different source revision.'
    [void](Get-EvidenceRecord (Join-Path $reliabilityPath 'source-inputs.json') $reliability.sourceManifestSha256)
    Assert-SourceManifest (Read-EvidenceJson (Join-Path $reliabilityPath 'source-inputs.json')) $sources
    foreach ($binary in @(Read-EvidenceJson (Join-Path $reliabilityPath 'binary-manifest.json'))) {
        $binaryPath = Resolve-EvidenceChild $repository $binary.path
        Require-OfflineEvidence ((Get-FileHash -LiteralPath $binaryPath -Algorithm SHA256).Hash -eq $binary.sha256) 'A reliability binary changed after collection.'
    }
    $testSummary = @()
    $reliabilityKinds = @('crash','host','dependency','publish','review','evidence','layout','boundary','hardening')
    Require-OfflineEvidence (@($reliability.tests).Count -eq 2 -and @($reliability.acceptance).Count -eq 18) 'Reliability evidence must contain both complete build configurations.'
    foreach ($configuration in @('Debug','Release')) {
        $tests = @($reliability.tests | Where-Object configuration -eq $configuration)
        Require-OfflineEvidence ($tests.Count -eq 1 -and $tests[0].counters.total -gt 0 -and $tests[0].counters.passed -eq $tests[0].counters.total -and $tests[0].counters.failed -eq 0) 'Reliability unit tests are missing or unsuccessful.'
        Assert-ReliabilityBinding $tests[0].binding $configuration
        $currentRun = Resolve-ReliabilityTestRun (Join-Path $repository ('.tmp.enh-g1-final-' + $configuration.ToLowerInvariant())) $configuration
        Require-OfflineEvidence ($currentRun.evidence.buildExitCode -eq 0 -and $currentRun.evidence.testExitCode -eq 0 -and
            $currentRun.evidence.trxSha256 -eq $tests[0].rawTrxSha256 -and (Get-FileHash -LiteralPath $currentRun.trx).Hash -eq $tests[0].rawTrxSha256) 'Reliability summary is not the latest successful test run.'
        foreach ($log in @('build','test')) {
            $latestHash = (Get-FileHash -LiteralPath (Join-Path $currentRun.runDirectory ($log + '.txt'))).Hash
            Require-OfflineEvidence ($latestHash -eq $currentRun.evidence.($log + 'LogSha256') -and $latestHash -eq (Get-FileHash -LiteralPath (Join-Path $reliabilityPath ($configuration.ToLowerInvariant() + '-' + $log + '.txt'))).Hash) 'Latest test logs do not match collected reliability evidence.'
        }
        $testSummary += @{configuration=$configuration;total=$tests[0].counters.total;passed=$tests[0].counters.passed;rawTrxSha256=$tests[0].rawTrxSha256}
        foreach ($kind in $reliabilityKinds) {
            $rows = @($reliability.acceptance | Where-Object { $_.configuration -eq $configuration -and $_.kind -eq $kind })
            Require-OfflineEvidence ($rows.Count -eq 1 -and $rows[0].total -gt 0 -and $rows[0].passed -eq $rows[0].total) 'A reliability acceptance group is missing or failed.'
            $latest = Resolve-LatestEvidence 'G1' $configuration @($kind + '-started.json') ($kind + '-acceptance.json')
            $recordPath = Resolve-EvidenceChild $PSScriptRoot $rows[0].path
            Require-OfflineEvidence ($recordPath -eq $latest.acceptancePath) 'A newer reliability acceptance run supersedes the collected summary.'
            [void](Get-EvidenceRecord $recordPath $rows[0].sha256)
            [void](Get-EvidenceRecord $latest.marker.path)
            $data = Read-EvidenceJson $recordPath
            Assert-ReliabilityBinding $data.binding $configuration
            Require-OfflineEvidence (@($data.cases).Count -eq $rows[0].total -and @($data.cases | Where-Object status -ne 'Passed').Count -eq 0) 'Reliability acceptance contains a failed or incomplete case.'
        }
    }
    $summary.reliability = @{summary=Get-EvidenceRecord (Join-Path $reliabilityPath 'summary.json');artifactManifest=Get-EvidenceRecord $reliabilityManifestPath
        tests=$testSummary;acceptanceTotal=($reliability.acceptance | Measure-Object total -Sum).Sum;acceptancePassed=($reliability.acceptance | Measure-Object passed -Sum).Sum}

    $cliNames = @('semantic-equivalence-and-snapshot','snapshot-roundtrip','empty-valid-baseline-added-warning','severity-increase-default-warning-gate','explicit-none-gate',
        'plan-scope-variant-identity','legacy-cost-evidence-change','parameter-value-association','parameter-reorder-equivalence','old-snapshot-schema',
        'configuration-mismatch','rule-version-mismatch','invalid-plan-and-structured-error-log','empty-input-directory','text-output-artifact','junit-output-artifact',
        'protect-plan-output','protect-plan-snapshot-output','protect-configuration-output','protect-configuration-snapshot-output','protect-read-options-output','protect-read-options-snapshot-output',
        'legacy-scan-default','legacy-block-scans','legacy-max-cost-block','legacy-max-cost-pass','legacy-invalid-max-cost')
    $workflowSteps = @('open-and-select-queryplan','variant-navigation','production-comparison','production-report-preview-and-export')
    $screenshots = @('01-query-facts.png','02-variant-navigation.png','03-comparison.png','04-redacted-report.png')
    $cliSummary = @(); $workspaceSummary = @()
    foreach ($configuration in @('Debug','Release')) {
        $latest = Resolve-LatestEvidence 'G2' $configuration @('offline-cli-started.json','cli-started.json') 'cli-acceptance.json'
        $cli = Read-EvidenceJson $latest.acceptancePath
        Require-OfflineEvidence ($cli.schemaVersion -eq 1 -and $cli.configuration -eq $configuration -and $cli.runId -eq $latest.name -and $cli.status -eq 'Passed' -and -not $cli.fatalError) 'Latest offline CLI run failed or has invalid identity.'
        Assert-ReliabilityBinding $cli.binding $configuration
        Require-OfflineEvidence (@($cli.cases).Count -eq 27 -and @($cli.cases | Where-Object status -ne 'Passed').Count -eq 0) 'All 27 CLI cases must pass.'
        foreach ($name in $cliNames) { Require-OfflineEvidence (@($cli.cases | Where-Object name -eq $name).Count -eq 1) "CLI scenario missing or duplicated: $name" }
        [void](Assert-RunArtifacts $latest.directory @($cli.artifacts))
        [void](Assert-RunArtifacts $latest.directory @($cli.fixtures))
        Assert-SourceManifest (Read-EvidenceJson (Join-Path $latest.directory 'source-manifest.json')) $sources
        foreach ($case in $cli.cases) {
            Require-OfflineEvidence ($case.exitCode -eq $case.expectedExitCode) 'CLI case did not produce its required exit code.'
            [void](Get-EvidenceRecord (Join-Path $latest.directory ($case.name + '.stdout.txt')) $case.stdoutSha256)
            [void](Get-EvidenceRecord (Join-Path $latest.directory ($case.name + '.stderr.txt')) $case.stderrSha256)
        }
        $cliSummary += @{configuration=$configuration;runId=$cli.runId;total=27;passed=27;started=Get-EvidenceRecord $latest.marker.path;acceptance=Get-EvidenceRecord $latest.acceptancePath}

        $latest = Resolve-LatestEvidence 'G2' $configuration @('offline-workspace-started.json') 'offline-workspace-acceptance.json'
        $workspace = Read-EvidenceJson $latest.acceptancePath
        Require-OfflineEvidence ($workspace.schemaVersion -eq 1 -and $workspace.configuration -eq $configuration -and $workspace.runId -eq $latest.name -and $workspace.status -eq 'Passed' -and $workspace.exitCode -eq 0 -and -not $workspace.error) 'Latest production workspace run failed or has invalid identity.'
        Require-OfflineEvidence ($workspace.humanKeyboardMouseSignoff -eq $false -and $workspace.multiplePhysicalDpiSignoff -eq $false) 'Automated workspace evidence cannot claim human or multiple physical DPI acceptance.'
        Assert-ReliabilityBinding $workspace.binding $configuration
        Assert-ReliabilityBinding $latest.marker.data.binding $configuration
        $artifactNames = Assert-RunArtifacts $latest.directory @($workspace.artifacts)
        foreach ($name in @($screenshots) + @('selected-report.json','offline-workspace-result.json','display.json')) { Require-OfflineEvidence ($artifactNames.Contains($name)) "Required workspace artifact missing: $name" }
        $workflow = Read-EvidenceJson (Join-Path $latest.directory 'offline-workspace-result.json')
        Require-OfflineEvidence ($workflow.status -eq 'Passed' -and @($workflow.steps).Count -eq 4 -and @($workflow.steps | Where-Object status -ne 'Passed').Count -eq 0) 'All four production workspace steps must pass.'
        foreach ($step in $workflowSteps) { Require-OfflineEvidence (@($workflow.steps | Where-Object step -eq $step).Count -eq 1) "Workspace step missing or duplicated: $step" }
        Require-OfflineEvidence (($workflow | ConvertTo-Json -Depth 20 -Compress) -ceq ($workspace.workflow | ConvertTo-Json -Depth 20 -Compress)) 'Workspace sidecar and embedded workflow disagree.'
        $display = Read-EvidenceJson (Join-Path $latest.directory 'display.json')
        Require-OfflineEvidence ($display.Win32Dpi -gt 0 -and $display.HumanKeyboardMouseSignoff -eq $false -and $display.MultiplePhysicalDpiSignoff -eq $false) 'Workspace display evidence is missing or overstates physical coverage.'
        Require-OfflineEvidence (@($workspace.runtimeBinaries).Count -gt 0) 'Executed workspace runtime has no binary manifest.'
        foreach ($binary in $workspace.runtimeBinaries) {
            Require-OfflineEvidence ((Get-FileHash -LiteralPath $binary.path).Hash -eq $binary.sha256 -and (Get-FileHash -LiteralPath $binary.sourcePath).Hash -eq $binary.sha256) 'Executed workspace binary differs from its compiled source.'
        }
        $workspaceSummary += @{configuration=$configuration;runId=$workspace.runId;total=4;passed=4;started=Get-EvidenceRecord $latest.marker.path;acceptance=Get-EvidenceRecord $latest.acceptancePath
            display=Get-EvidenceRecord (Join-Path $latest.directory 'display.json');screenshots=@($screenshots | ForEach-Object { Get-EvidenceRecord (Join-Path $latest.directory $_) })}
    }
    $summary.offlineCli = $cliSummary
    $summary.offlineWorkspace = $workspaceSummary
    $summary.offlineAcceptanceTotal = 62
    $summary.offlineAcceptancePassed = 62
    $summary.limitations = @('Automated production WPF workflow is verified; human keyboard/mouse acceptance is pending.',
        'Only the runtime display DPI recorded for each run was exercised; multiple physical DPI acceptance is pending.',
        'Synthetic offline fixtures; no new SQL Server version/database matrix or generated coverage report.',
        'Console Ctrl+C delivery was not exercised by the subprocess CLI suite; cancellation is covered by managed tests.')
    Assert-SourceManifest @(Get-ReliabilitySources) $sources
    foreach ($entry in @($verified.GetEnumerator())) {
        Require-OfflineEvidence ((Get-FileHash -LiteralPath $entry.Key).Hash -eq $entry.Value.sha256) 'An evidence input changed during collection.'
    }
    $summary.automatedStatus = 'Passed'
    $summary.completedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    Save-EvidenceJson 'summary.json' $summary
    [void](Get-EvidenceRecord (Join-Path $output 'summary.json'))
    Save-EvidenceJson 'artifact-manifest.json' @($verified.Values | Sort-Object path)
    Write-Host "Offline automated evidence: $output; G2 remains PendingHumanAcceptance."
}
catch {
    $summary.automatedStatus = 'Failed'
    $summary.completedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    $summary.error = $_.Exception.Message
    Save-EvidenceJson 'summary.json' $summary
    $failedArtifacts = @('summary.json','source-inputs.json' | ForEach-Object {
        $path = Join-Path $output $_
        if (Test-Path -LiteralPath $path -PathType Leaf) { @{path=$_;bytes=(Get-Item -LiteralPath $path).Length;sha256=(Get-FileHash -LiteralPath $path).Hash} }
    })
    Save-EvidenceJson 'artifact-manifest.json' $failedArtifacts
    Write-Error $summary.error
    exit 1
}
