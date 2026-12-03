#requires -Version 7.0
[CmdletBinding()]
param(
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$ArtifactsPath
)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
. (Join-Path $PSScriptRoot 'ReliabilityEvidence.ps1')
$runId = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + $Configuration + '-cli-' + [guid]::NewGuid().ToString('N')
$summaryRoot = Join-Path $PSScriptRoot "G2/$runId"
$fixtureRoot = Join-Path $summaryRoot 'fixtures'
[void][IO.Directory]::CreateDirectory($fixtureRoot)
$script:caseResults = [Collections.Generic.List[object]]::new()
$binding = $null
$fatalError = $null
$script:cliPath = $null
$utf8 = [Text.UTF8Encoding]::new($false)

function Assert-Offline([bool]$Condition, [string]$Reason) {
    if (-not $Condition) { throw $Reason }
}
function Save-OfflineText([string]$Path, [string]$Value) {
    $temporary = $Path + '.tmp.' + [guid]::NewGuid().ToString('N')
    try {
        [IO.File]::WriteAllText($temporary, $Value, $utf8)
        # Each run owns a fresh directory. Publish a complete file and reject any
        # accidental reuse of an existing fixture or evidence artifact.
        [IO.File]::Move($temporary, $Path, $false)
    }
    finally {
        if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary -Force }
    }
}
function Save-OfflineJson([string]$Path, $Value) {
    Save-OfflineText $Path ($Value | ConvertTo-Json -Depth 40)
}
function Copy-OfflineSnapshot([string]$Source, [string]$Destination, [scriptblock]$Edit) {
    $snapshot = Get-Content -LiteralPath $Source -Raw | ConvertFrom-Json -AsHashtable
    & $Edit $snapshot
    Save-OfflineJson $Destination $snapshot
}
function Invoke-OfflineCli([string]$Name, [string[]]$Arguments, [int]$ExpectedExit,
    [scriptblock]$Verify, [switch]$JsonOutput) {
    $child = $null
    $stdoutTask = $null
    $stderrTask = $null
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $prefix = Join-Path $summaryRoot $Name
    $record = [ordered]@{ name=$Name; status='Failed'; expectedExitCode=$ExpectedExit; arguments=$Arguments }
    try {
        $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
        $info.WorkingDirectory = $repository
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $info.RedirectStandardError = $true
        $info.StandardOutputEncoding = $utf8
        $info.StandardErrorEncoding = $utf8
        $info.ArgumentList.Add($script:cliPath)
        foreach ($argument in $Arguments) { $info.ArgumentList.Add($argument) }
        $child = [Diagnostics.Process]::Start($info)
        $record.processId = $child.Id
        $stdoutTask = $child.StandardOutput.ReadToEndAsync()
        $stderrTask = $child.StandardError.ReadToEndAsync()
        $timedOut = -not $child.WaitForExit(45000)
        if ($timedOut) {
            $child.Kill($true)
            [void]$child.WaitForExit(5000)
        }
        $output = $stdoutTask.GetAwaiter().GetResult()
        $errorOutput = $stderrTask.GetAwaiter().GetResult()
        [IO.File]::WriteAllText($prefix + '.stdout.txt', $output, $utf8)
        [IO.File]::WriteAllText($prefix + '.stderr.txt', $errorOutput, $utf8)
        $record.stdoutSha256 = (Get-FileHash -LiteralPath ($prefix + '.stdout.txt')).Hash
        $record.stderrSha256 = (Get-FileHash -LiteralPath ($prefix + '.stderr.txt')).Hash
        $record.exitCode = $child.ExitCode
        Assert-Offline (-not $timedOut) 'CLI subprocess exceeded its 45-second watchdog.'
        Assert-Offline ($child.ExitCode -eq $ExpectedExit) "Expected exit $ExpectedExit; actual $($child.ExitCode)."
        if ($Configuration -eq 'Release') {
            Assert-Offline ($errorOutput -notmatch '\[(DEBUG|WARN|WARNING|INFO|VERBOSE)\]') 'Release stderr contains a log level excluded by the reliability policy.'
        }
        $parsed = $null
        if ($JsonOutput) {
            # Parse the entire stdout, so banners/logging before or after JSON fail.
            $jsonDocument = [Text.Json.JsonDocument]::Parse($output)
            $jsonDocument.Dispose()
            $parsed = ConvertFrom-Json -InputObject $output -AsHashtable
        }
        $observed = [pscustomobject]@{ Output=$output; Error=$errorOutput; ExitCode=$child.ExitCode }
        if ($null -ne $Verify) { & $Verify $observed $parsed }
        $record.status = 'Passed'
    }
    catch { $record.error = $_.Exception.Message }
    finally {
        if ($null -ne $child) {
            if (-not $child.HasExited) { $child.Kill($true); [void]$child.WaitForExit(5000) }
            $child.Dispose()
        }
        $record.elapsedSeconds = $clock.Elapsed.TotalSeconds
        $script:caseResults.Add($record)
        Write-Host "$Configuration offline-cli $Name : $($record.status)"
    }
}

Write-ReliabilityStarted $summaryRoot 'offline-cli'
try {
    if ([string]::IsNullOrWhiteSpace($ArtifactsPath)) {
        $binaryDirectory = Join-Path $repository "SqlXmlAnalyzer.CLI/bin/$Configuration/net8.0"
    } else {
        $artifactRoot = [IO.Path]::GetFullPath($ArtifactsPath, $repository)
        $lower = $Configuration.ToLowerInvariant()
        $candidates = @(
            (Join-Path $artifactRoot "bin/SqlXmlAnalyzer.CLI/$lower"),
            (Join-Path $artifactRoot "bin/SqlXmlAnalyzer.CLI/${lower}_net8.0"),
            (Join-Path $artifactRoot "bin/SqlXmlAnalyzer.CLI/$Configuration/net8.0")
        )
        $binaryDirectory = $candidates | Where-Object { Test-Path -LiteralPath (Join-Path $_ 'SqlXmlAnalyzer.CLI.dll') -PathType Leaf } | Select-Object -First 1
        Assert-Offline (-not [string]::IsNullOrWhiteSpace($binaryDirectory)) 'ArtifactsPath does not contain a built CLI for this configuration.'
    }
    $script:cliPath = Join-Path $binaryDirectory 'SqlXmlAnalyzer.CLI.dll'
    Assert-Offline (Test-Path -LiteralPath $script:cliPath -PathType Leaf) 'Build the solution before running offline CLI acceptance.'
    $binaryPaths = @(Get-ChildItem -LiteralPath $binaryDirectory -File | Where-Object {
        $_.Name -like 'SqlXmlAnalyzer*.dll' -or $_.Name -like 'SqlXmlAnalyzer*.exe' -or
        $_.Name -like 'SqlXmlAnalyzer*.runtimeconfig.json' -or $_.Name -like 'SqlXmlAnalyzer*.deps.json' -or $_.Name -eq 'RuleConfiguration.json'
    } | ForEach-Object { [IO.Path]::GetRelativePath($repository, $_.FullName).Replace('\','/') })
    $binding = Get-ReliabilityBinding $Configuration $binaryPaths
    Save-OfflineJson (Join-Path $summaryRoot 'source-manifest.json') @(Get-ReliabilitySources)

    $before = Join-Path $fixtureRoot 'before.sqlplan'
    $after = Join-Path $fixtureRoot 'renumbered.sqlplan'
    $healthy = Join-Path $fixtureRoot 'balanced-scan.sqlplan'
    $broken = Join-Path $fixtureRoot 'broken.sqlplan'
    $emptyInput = Join-Path $fixtureRoot 'empty-input'
    $config = Join-Path $fixtureRoot 'rules.json'
    $readOptions = Join-Path $fixtureRoot 'read-options.json'
    $baseline = Join-Path $fixtureRoot 'captured-baseline.json'
    $emptyBaseline = Join-Path $fixtureRoot 'frozen-empty-baseline.json'
    $lowerSeverity = Join-Path $fixtureRoot 'frozen-info-baseline.json'
    $differentConfig = Join-Path $fixtureRoot 'frozen-other-configuration.json'
    $differentVersion = Join-Path $fixtureRoot 'frozen-other-rule-version.json'
    $oldSchema = Join-Path $fixtureRoot 'frozen-old-schema.json'
    $constantBefore = Join-Path $fixtureRoot 'constant-before.sqlplan'
    $constantVariant = Join-Path $fixtureRoot 'constant-variant.sqlplan'
    $constantCost = Join-Path $fixtureRoot 'constant-cost.sqlplan'
    $parametersBefore = Join-Path $fixtureRoot 'parameters-before.sqlplan'
    $parametersSwapped = Join-Path $fixtureRoot 'parameters-swapped.sqlplan'
    $parametersReordered = Join-Path $fixtureRoot 'parameters-reordered.sqlplan'
    [void][IO.Directory]::CreateDirectory($emptyInput)
    # Synthetic fixture. All object identity parts are explicit; no database or network is used.
    $plan = @'
<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan" Version="1.539" Build="16.0.1000.6"><BatchSequence><Batch><Statements>
<StmtSimple StatementId="1" StatementText="SELECT * FROM dbo.T" StatementSubTreeCost="2"><QueryPlan>
<RelOp NodeId="0" PhysicalOp="Table Scan" LogicalOp="Table Scan" EstimateRows="1" EstimatedTotalSubtreeCost="2" TableCardinality="10000" Parallel="false">
<RunTimeInformation><RunTimeCountersPerThread Thread="0" ActualRows="10000" ActualExecutions="1"/></RunTimeInformation>
<TableScan><Object Server="[fixture-server]" Database="[fixture-db]" Schema="[dbo]" Table="[T]"/></TableScan>
</RelOp></QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>
'@
    Save-OfflineText $before $plan
    Save-OfflineText $after ($plan.Replace('NodeId="0"', 'NodeId="91"').Replace('SELECT * FROM dbo.T', 'select  *  from dbo.T'))
    Save-OfflineText $healthy ($plan.Replace('EstimateRows="1"', 'EstimateRows="10000"'))
    Save-OfflineText $broken '<broken>'
    Save-OfflineText $config '{"Rules":[]}'
    Save-OfflineText $readOptions '{}'
    $constantPlan = @'
<ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan"><BatchSequence><Batch><Statements>
<StmtSimple StatementText="SELECT 1"><QueryPlan QueryVariantID="1">
<RelOp NodeId="0" PhysicalOp="Constant Scan" LogicalOp="Constant Scan" EstimateCPU="1" EstimateIO="0" EstimatedTotalSubtreeCost="1"><ConstantScan/></RelOp>
</QueryPlan></StmtSimple></Statements></Batch></BatchSequence></ShowPlanXML>
'@
    Save-OfflineText $constantBefore $constantPlan
    Save-OfflineText $constantVariant ($constantPlan.Replace('QueryVariantID="1"', 'QueryVariantID="2"'))
    Save-OfflineText $constantCost ($constantPlan.Replace('EstimateCPU="1"', 'EstimateCPU="5"').Replace('EstimatedTotalSubtreeCost="1"', 'EstimatedTotalSubtreeCost="5"'))
    $parameterP = '<ColumnReference Column="@p" ParameterDataType="int" ParameterCompiledValue="(1)" ParameterRuntimeValue="(3)"/>'
    $parameterQ = '<ColumnReference Column="@q" ParameterDataType="int" ParameterCompiledValue="(2)" ParameterRuntimeValue="(4)"/>'
    $parameterPlan = $constantPlan.Replace('StatementText="SELECT 1"', 'StatementText="SELECT @p, @q"').Replace(
        '<QueryPlan QueryVariantID="1">', '<QueryPlan><ParameterList><!--parameters--></ParameterList>')
    Save-OfflineText $parametersBefore ($parameterPlan.Replace('<!--parameters-->', $parameterP + $parameterQ))
    Save-OfflineText $parametersSwapped ($parameterPlan.Replace('<!--parameters-->',
        $parameterP.Replace('ParameterRuntimeValue="(3)"', 'ParameterRuntimeValue="(4)"') +
        $parameterQ.Replace('ParameterRuntimeValue="(4)"', 'ParameterRuntimeValue="(3)"')))
    Save-OfflineText $parametersReordered ($parameterPlan.Replace('<!--parameters-->', $parameterQ + $parameterP))
    $protected = @($before, $after, $healthy, $broken, $config, $readOptions,
        $constantBefore, $constantVariant, $constantCost, $parametersBefore, $parametersSwapped, $parametersReordered) | ForEach-Object {
        @{path=$_;sha256=(Get-FileHash -LiteralPath $_).Hash}
    }
    $common = @('--config', $config)
    Invoke-OfflineCli 'semantic-equivalence-and-snapshot' (@('compare-baseline', $before, $after) + $common + @('--snapshot-output', $baseline)) 0 {
        param($observed, $json)
        Assert-Offline ($json.SchemaVersion -eq 'ENH-A04/2.0' -and $json.Complete -and $json.ExitCode -eq 0) 'Equivalent plans must produce a complete successful comparison using the current fingerprint schema.'
        Assert-Offline (@($json.Changes).Count -gt 0) 'Fixture must contain actual diagnostics to exercise matching.'
        Assert-Offline (@($json.Changes | Where-Object Kind -ne 'Unchanged').Count -eq 0) 'Node renumbering and SQL formatting created semantic changes.'
        Assert-Offline (Test-Path -LiteralPath $baseline -PathType Leaf) 'Snapshot output is missing.'
    } -JsonOutput
    Invoke-OfflineCli 'snapshot-roundtrip' (@('compare-baseline', $baseline, $before) + $common) 0 {
        param($observed, $json)
        Assert-Offline ($json.Complete -and @($json.Changes | Where-Object Kind -ne 'Unchanged').Count -eq 0) 'Captured snapshot did not roundtrip.'
    } -JsonOutput

    Invoke-OfflineCli 'plan-scope-variant-identity' (@('compare-baseline', $constantBefore, $constantVariant) + $common) 1 {
        param($observed, $json)
        $changes = @($json.Changes | Where-Object { ($_.Before -and $_.Before.SemanticCode -eq 'RULE_022_HIGH_COST_OP') -or ($_.After -and $_.After.SemanticCode -eq 'RULE_022_HIGH_COST_OP') })
        Assert-Offline ($json.Complete -and $json.ExitCode -eq 1) 'Changing only QueryVariantID must apply the new Warning diagnostic gate.'
        Assert-Offline ($changes.Count -eq 2 -and @($changes | Where-Object Kind -eq 'Resolved').Count -eq 1 -and
            @($changes | Where-Object { $_.Kind -eq 'Added' -and $_.Blocks }).Count -eq 1) 'Plan-scope high-cost diagnostics reused another variant identity.'
    } -JsonOutput
    Invoke-OfflineCli 'legacy-cost-evidence-change' (@('compare-baseline', $constantBefore, $constantCost) + $common) 0 {
        param($observed, $json)
        $changes = @($json.Changes | Where-Object { ($_.Before -and $_.Before.SemanticCode -eq 'RULE_022_HIGH_COST_OP') -or ($_.After -and $_.After.SemanticCode -eq 'RULE_022_HIGH_COST_OP') })
        Assert-Offline ($json.Complete -and $json.ExitCode -eq 0 -and $changes.Count -eq 1 -and
            $changes[0].Kind -eq 'EvidenceChanged' -and -not $changes[0].Blocks) 'Legacy high-cost evidence changed from 1 to 5 without an EvidenceChanged result.'
    } -JsonOutput
    Invoke-OfflineCli 'parameter-value-association' (@('compare-baseline', $parametersBefore, $parametersSwapped) + $common) 0 {
        param($observed, $json)
        $changes = @($json.Changes | Where-Object { ($_.Before -and $_.Before.SemanticCode -eq 'PARAMETER_VALUE_DIFFERENCE') -or ($_.After -and $_.After.SemanticCode -eq 'PARAMETER_VALUE_DIFFERENCE') })
        Assert-Offline ($json.Complete -and $json.ExitCode -eq 0 -and $changes.Count -eq 1 -and
            $changes[0].Kind -eq 'EvidenceChanged') 'Swapping runtime values between parameters lost their parameter association.'
    } -JsonOutput
    Invoke-OfflineCli 'parameter-reorder-equivalence' (@('compare-baseline', $parametersBefore, $parametersReordered) + $common) 0 {
        param($observed, $json)
        $changes = @($json.Changes | Where-Object { ($_.Before -and $_.Before.SemanticCode -eq 'PARAMETER_VALUE_DIFFERENCE') -or ($_.After -and $_.After.SemanticCode -eq 'PARAMETER_VALUE_DIFFERENCE') })
        Assert-Offline ($json.Complete -and $json.ExitCode -eq 0 -and $changes.Count -eq 1 -and
            $changes[0].Kind -eq 'Unchanged') 'Reordering identical parameter elements changed their diagnostic evidence.'
    } -JsonOutput

    # Derive separate synthetic frozen baselines. Never edit the actual snapshot artifact.
    Copy-OfflineSnapshot $baseline $emptyBaseline { param($snapshot) $snapshot.Entries = @() }
    Copy-OfflineSnapshot $baseline $lowerSeverity { param($snapshot) foreach ($entry in $snapshot.Entries) { $entry.Severity = 'Info' } }
    Copy-OfflineSnapshot $baseline $differentConfig { param($snapshot) $snapshot.ConfigurationFingerprint = 'A' * 64 }
    Copy-OfflineSnapshot $baseline $differentVersion { param($snapshot) $snapshot.RuleVersions['RULE_004_ESTIMATE_MISMATCH'] = '99.0.0' }
    Copy-OfflineSnapshot $baseline $oldSchema { param($snapshot) $snapshot.SchemaVersion = 'ENH-A04/1.0' }

    Invoke-OfflineCli 'empty-valid-baseline-added-warning' (@('compare-baseline', $emptyBaseline, $before) + $common) 1 {
        param($observed, $json)
        Assert-Offline ($json.Complete -and $json.ExitCode -eq 1) 'An explicitly empty baseline must be accepted and apply the Warning gate.'
        Assert-Offline (@($json.Changes | Where-Object { $_.Kind -eq 'Added' -and $_.Blocks }).Count -gt 0) 'New diagnostics did not block.'
    } -JsonOutput
    Invoke-OfflineCli 'severity-increase-default-warning-gate' (@('compare-baseline', $lowerSeverity, $before) + $common) 1 {
        param($observed, $json)
        Assert-Offline ($json.Complete -and @($json.Changes | Where-Object { $_.Kind -eq 'SeverityChanged' -and $_.Blocks }).Count -gt 0) 'Severity increase did not block.'
        Assert-Offline (@($json.Changes | Where-Object Kind -eq 'Added').Count -eq 0) 'Severity changes must match existing identities.'
    } -JsonOutput
    Invoke-OfflineCli 'explicit-none-gate' (@('compare-baseline', $emptyBaseline, $before) + $common + @('--fail-on', 'None')) 0 {
        param($observed, $json)
        Assert-Offline ($json.Complete -and @($json.Changes | Where-Object Blocks).Count -eq 0) 'The explicit None gate was ignored.'
    } -JsonOutput
    foreach ($mismatch in @(
        @{name='configuration-mismatch'; path=$differentConfig; reason='CONFIGURATION_MISMATCH'},
        @{name='rule-version-mismatch'; path=$differentVersion; reason='RULE_VERSION_MISMATCH'},
        @{name='old-snapshot-schema'; path=$oldSchema; reason='BASELINE_SCHEMA_MISMATCH'})) {
        Invoke-OfflineCli $mismatch.name (@('compare-baseline', $mismatch.path, $before) + $common) 2 {
            param($observed, $json)
            Assert-Offline (-not $json.Complete -and $json.Reasons -contains $mismatch.reason) 'Snapshot incompatibility must be explicit and non-successful.'
        } -JsonOutput
    }
    Invoke-OfflineCli 'invalid-plan-and-structured-error-log' (@('compare-baseline', $broken, $before) + $common) 2 {
        param($observed, $json)
        Assert-Offline (-not $json.Complete -and $json.Reasons -contains 'BASELINE_INPUT_FAILED') 'Invalid XML must not produce a successful empty comparison.'
        Assert-Offline ($observed.Error -match '\[ERROR\].*EventId=BASELINE_INPUT_FAILED') 'Invalid input did not produce a structured Error log.'
    } -JsonOutput
    Invoke-OfflineCli 'empty-input-directory' (@('compare-baseline', $emptyInput, $emptyInput) + $common) 2 {
        param($observed, $json)
        Assert-Offline (-not $json.Complete) 'An empty input directory must not mean a clean baseline.'
    } -JsonOutput

    $textReport = Join-Path $summaryRoot 'comparison.txt'
    Invoke-OfflineCli 'text-output-artifact' (@('compare-baseline', $before, $after) + $common + @('--format', 'text', '--output', $textReport)) 0 {
        param($observed, $json)
        Assert-Offline ([string]::IsNullOrWhiteSpace($observed.Output)) 'File output must not mix a second report into stdout.'
        $text = Get-Content -LiteralPath $textReport -Raw
        Assert-Offline ($text -match 'ENH-A04/2\.0 Complete=True ExitCode=0' -and $text -match 'Unchanged:') 'The text artifact is invalid.'
    }
    $junitReport = Join-Path $summaryRoot 'comparison.junit.xml'
    Invoke-OfflineCli 'junit-output-artifact' (@('compare-baseline', $emptyBaseline, $before) + $common + @('--format', 'junit', '--output', $junitReport)) 1 {
        param($observed, $json)
        Assert-Offline ([string]::IsNullOrWhiteSpace($observed.Output)) 'JUnit file output must leave stdout empty.'
        [xml]$junit = Get-Content -LiteralPath $junitReport -Raw
        Assert-Offline ($junit.DocumentElement.LocalName -eq 'testsuite' -and [int]$junit.DocumentElement.GetAttribute('failures') -gt 0 -and
            $junit.SelectNodes('/testsuite/testcase/failure').Count -gt 0) 'JUnit lacks failing testcase evidence.'
    }

    foreach ($target in @(@{name='plan';path=$before}, @{name='configuration';path=$config}, @{name='read-options';path=$readOptions})) {
        foreach ($outputOption in @('--output', '--snapshot-output')) {
            $mode = $outputOption.TrimStart('-')
            Invoke-OfflineCli "protect-$($target.name)-$mode" (@('compare-baseline', $before, $after) + $common + @('--read-options', $readOptions, $outputOption, $target.path)) 2 {
                param($observed, $json)
                Assert-Offline (-not $json.Complete) 'Writing over an input must fail.'
                foreach ($file in $protected) {
                    Assert-Offline ((Get-FileHash -LiteralPath $file.path).Hash -eq $file.sha256) 'An input plan/configuration/read-options file was changed.'
                }
            } -JsonOutput
        }
    }

    foreach ($legacy in @(
        @{name='legacy-scan-default'; extra=@(); code=0},
        @{name='legacy-block-scans'; extra=@('--block-scans'); code=1},
        @{name='legacy-max-cost-block'; extra=@('--max-cost','1'); code=1},
        @{name='legacy-max-cost-pass'; extra=@('--max-cost','3'); code=0},
        @{name='legacy-invalid-max-cost'; extra=@('--max-cost','NaN'); code=2})) {
        Invoke-OfflineCli $legacy.name (@('--path', $healthy, '--config', $config, '--format', 'json') + $legacy.extra) $legacy.code {
            param($observed, $json)
            if ($legacy.code -ne 2) {
                $document = [Text.Json.JsonDocument]::Parse($observed.Output)
                $document.Dispose()
            }
        }
    }
    if ($Configuration -eq 'Debug') {
        $debugText = Get-Content -LiteralPath (Join-Path $summaryRoot 'semantic-equivalence-and-snapshot.stderr.txt') -Raw
        Assert-Offline ($debugText -match '\[DEBUG\]' -and $debugText -match '\[WARN(?:ING)?\]') 'Debug build did not expose Debug and Warning diagnostics.'
    }
    foreach ($file in $protected) { Assert-Offline ((Get-FileHash -LiteralPath $file.path).Hash -eq $file.sha256) 'Final input integrity check failed.' }
    Assert-ReliabilityBinding $binding $Configuration
}
catch { $fatalError = $_.Exception.Message }
finally {
    $artifacts = @(Get-ChildItem -LiteralPath $summaryRoot -File | Where-Object Extension -in '.txt','.xml','.json' | ForEach-Object {
        @{path=$_.Name;sha256=(Get-FileHash -LiteralPath $_.FullName).Hash;bytes=$_.Length}
    })
    $fixtures = @(Get-ChildItem -LiteralPath $fixtureRoot -File | ForEach-Object {
        @{path=('fixtures/' + $_.Name);sha256=(Get-FileHash -LiteralPath $_.FullName).Hash;bytes=$_.Length}
    })
    $passed = $null -eq $fatalError -and $script:caseResults.Count -eq 27 -and @($script:caseResults | Where-Object status -ne 'Passed').Count -eq 0
    $record = [ordered]@{schemaVersion=1;task='ENH-A04/A05';runId=$runId;configuration=$Configuration;binding=$binding
        status=$(if($passed){'Passed'}else{'Failed'});fatalError=$fatalError;cases=$script:caseResults.ToArray();artifacts=$artifacts;fixtures=$fixtures
        limitations=@('Synthetic offline fixtures; no SQL Server or external network was used.', 'Cancellation exit 130 is covered by the managed pre-cancel unit test; a real console Ctrl+C delivery was not exercised here.', 'Crash/minidump process guarantees are verified by the separate G1 reliability acceptance.')}
    Save-OfflineJson (Join-Path $summaryRoot 'cli-acceptance.json') $record
    Write-Host "Evidence: $summaryRoot"
}
if (-not $passed) { exit 1 }
exit 0
