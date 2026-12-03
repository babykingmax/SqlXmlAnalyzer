#requires -Version 7.0
[CmdletBinding()]
param(
    [string]$RepositoryPath = (Join-Path $PSScriptRoot '..\..'),
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug'
)

$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path -LiteralPath $RepositoryPath).Path
$utf8 = [System.Text.UTF8Encoding]::new($false)
$commands = [System.Collections.Generic.List[object]]::new()
$artifacts = [System.Collections.Generic.List[string]]::new()
$started = [DateTimeOffset]::UtcNow
$excludedPattern = '(?i)(^|/)(\.git|bin|obj|\.vs|publish(?:-[^/]*)?|backups|\.tmp\.[^/]*)(/|$)'

function Invoke-CapturedProcess {
    param([string]$Executable, [string[]]$ArgumentList)
    $info = [System.Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $Executable
    $info.WorkingDirectory = $repository
    $info.UseShellExecute = $false
    $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.StandardOutputEncoding = $utf8
    $info.StandardErrorEncoding = $utf8
    foreach ($argument in $ArgumentList) { $info.ArgumentList.Add($argument) }
    $process = [System.Diagnostics.Process]::new()
    $process.StartInfo = $info
    $commandStarted = [DateTimeOffset]::UtcNow
    try {
        [void]$process.Start()
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        $timedOut = -not $process.WaitForExit(900000)
        if ($timedOut) {
            $process.Kill($true)
            if (-not $process.WaitForExit(10000)) { throw 'Timed-out capture process could not be stopped.' }
        }
        return [pscustomobject]@{
            executable = $Executable
            arguments = $ArgumentList
            startedUtc = $commandStarted.ToString('o')
            finishedUtc = [DateTimeOffset]::UtcNow.ToString('o')
            exitCode = $(if ($timedOut) { 124 } else { $process.ExitCode })
            stdout = $stdoutTask.GetAwaiter().GetResult()
            stderr = $stderrTask.GetAwaiter().GetResult()
        }
    }
    finally { $process.Dispose() }
}

function Get-GitText {
    param([string[]]$ArgumentList)
    $result = Invoke-CapturedProcess 'git' (@('-c', 'core.quotepath=false') + $ArgumentList)
    if ($result.exitCode -ne 0) { throw "Git failed: $($result.stderr)" }
    return $result.stdout
}

function Get-PathLines {
    param([string]$Value)
    return @($Value -split '\r?\n' | Where-Object { $_ -ne '' })
}

function Test-InScope {
    param([string]$Path)
    # Historical evidence is not a build input. Keep top-level plans and the capture tools.
    return $Path -notmatch $excludedPattern -and
        $Path -notmatch '(?i)^DOCS/(baselines/IMP-01/|verification/|implementation/|acceptance/|review-evidence/)' -and
        $Path -notmatch '(?i)(^|/)(TestResults)(/|$)'
}

# Start with Git's tracked inventory; never recursively enumerate the workspace.
$trackedText = Get-GitText @('ls-files')
$head = (Get-GitText @('rev-parse', 'HEAD')).Trim()
$runId = '{0}_{1}_{2}' -f $started.ToString('yyyyMMddTHHmmssfffZ'), $head.Substring(0, 12), [guid]::NewGuid().ToString('N').Substring(0, 8)
$runDirectory = Join-Path $repository "DOCS/verification/enhancement/G0/$runId-$Configuration"
if (Test-Path -LiteralPath $runDirectory) { throw 'Refusing to overwrite an existing baseline.' }
[void][System.IO.Directory]::CreateDirectory($runDirectory)

function Write-Artifact {
    param([string]$RelativePath, [string]$Content)
    $destination = Join-Path $runDirectory $RelativePath
    [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($destination))
    [System.IO.File]::WriteAllText($destination, $Content, $utf8)
    if (-not $artifacts.Contains($RelativePath)) { $artifacts.Add($RelativePath) }
}

function Write-JsonArtifact {
    param([string]$RelativePath, [object]$Value)
    Write-Artifact $RelativePath (ConvertTo-Json -InputObject $Value -Depth 20)
}

function Save-Command {
    param([string]$Name, [string]$Executable, [string[]]$ArgumentList)
    $result = Invoke-CapturedProcess $Executable $ArgumentList
    Write-Artifact "$Name.stdout.txt" $result.stdout
    Write-Artifact "$Name.stderr.txt" $result.stderr
    $commands.Add([pscustomobject]@{
        name = $Name; executable = $Executable; arguments = $ArgumentList
        startedUtc = $result.startedUtc; finishedUtc = $result.finishedUtc; exitCode = $result.exitCode
        stdout = "$Name.stdout.txt"; stderr = "$Name.stderr.txt"
    })
    Write-Host "$Name : exit $($result.exitCode)"
    return $result
}

$tracked = @(Get-PathLines $trackedText | Where-Object { Test-InScope $_ })
$untracked = @(Get-PathLines (Get-GitText @('ls-files', '--others', '--exclude-standard')) | Where-Object { Test-InScope $_ })
$inputPaths = @(@($tracked) + @($untracked) | Sort-Object -Unique)
$sourcePaths = @($inputPaths | Where-Object { $_ -match '\.(cs|xaml|csproj)$' })
$configPaths = @($inputPaths | Where-Object { $_ -match '(\.csproj$|\.props$|\.sln$|(^|/)(RuleConfiguration\.json|global\.json|NuGet\.Config|nuget\.config|packages\.lock\.json|\.editorconfig|\.gitattributes|\.gitignore)$|^\.github/workflows/)' })
$fixturePaths = @($inputPaths | Where-Object { $_ -notmatch '^DOCS/' -and
    ($_ -match '\.(sqlplan|xdl|xel|sql|pesession)$' -or $_ -match '^SqlXmlAnalyzer.Tests/TestData/Compatibility/') })
$changedPaths = @(@(Get-PathLines (Get-GitText @('diff', '--name-only'))) + @(Get-PathLines (Get-GitText @('diff', '--cached', '--name-only'))) | Where-Object { Test-InScope $_ } | Sort-Object -Unique)
$snapshotPaths = @(@($untracked) + @($changedPaths) + @($configPaths) + @($fixturePaths) | Sort-Object -Unique)

Write-Artifact 'git-ls-files.txt' $trackedText
Write-Artifact 'git-index.txt' (Get-GitText @('ls-files', '--stage'))
Write-Artifact 'git-status-before.txt' (Get-GitText @('status', '--short', '--untracked-files=all'))
Write-Artifact 'git-branch.txt' (Get-GitText @('branch', '--show-current'))
Write-Artifact 'source-inventory.txt' (($sourcePaths -join "`n") + "`n")
Write-Artifact 'untracked-inputs.txt' (($untracked -join "`n") + "`n")
# Only changed paths need patches; passing the entire inventory exceeds Windows command limits.
$workingPatch = [System.Text.StringBuilder]::new()
$indexPatch = [System.Text.StringBuilder]::new()
foreach ($path in $changedPaths) {
    [void]$workingPatch.Append((Get-GitText @('diff', '--binary', '--full-index', '--no-ext-diff', '--no-textconv', '--', $path)))
    [void]$indexPatch.Append((Get-GitText @('diff', '--cached', '--binary', '--full-index', '--no-ext-diff', '--no-textconv', '--', $path)))
}
Write-Artifact 'working-tree.patch' $workingPatch.ToString()
Write-Artifact 'index.patch' $indexPatch.ToString()

$manifest = @(
    foreach ($path in $inputPaths) {
        $absolute = Join-Path $repository $path
        $exists = Test-Path -LiteralPath $absolute -PathType Leaf
        [pscustomobject]@{
            path = $path; tracked = $tracked -contains $path; exists = $exists
            bytes = $(if ($exists) { (Get-Item -LiteralPath $absolute).Length } else { $null })
            sha256 = $(if ($exists) { (Get-FileHash -LiteralPath $absolute -Algorithm SHA256).Hash } else { $null })
        }
    }
)
Write-JsonArtifact 'input-manifest.json' $manifest
Write-JsonArtifact 'configuration-manifest.json' @($manifest | Where-Object { $configPaths -contains $_.path })
Write-JsonArtifact 'fixture-manifest.json' @($manifest | Where-Object { $fixturePaths -contains $_.path })
Write-JsonArtifact 'compatibility-manifest.json' @($manifest | Where-Object { $_.path -match '^SqlXmlAnalyzer.Tests/TestData/Compatibility/' })
foreach ($path in $snapshotPaths) {
    $source = Join-Path $repository $path
    if (Test-Path -LiteralPath $source -PathType Leaf) {
        # A non-code suffix prevents root SDK globs from compiling archived C#/XAML.
        $relative = "snapshots/$path.snapshot"
        $destination = Join-Path $runDirectory $relative
        [void][System.IO.Directory]::CreateDirectory([System.IO.Path]::GetDirectoryName($destination))
        [System.IO.File]::Copy($source, $destination, $false)
        $artifacts.Add($relative)
    }
}

$sdk = Save-Command 'sdk-version' 'dotnet' @('--version')
$null = Save-Command 'sdk-info' 'dotnet' @('--info')
$null = Save-Command 'sdk-list' 'dotnet' @('--list-sdks')
$null = Save-Command 'runtime-list' 'dotnet' @('--list-runtimes')
$null = Save-Command 'git-version' 'git' @('--version')
$properties = Save-Command 'evaluated-properties' 'dotnet' @('msbuild', 'SqlXmlAnalyzer.csproj', '-nologo', "-p:Configuration=$Configuration", '-getProperty:Version,AssemblyVersion,InformationalVersion,TargetFramework,Configuration')
Write-JsonArtifact 'environment.json' ([ordered]@{
    repository = $repository; operatingSystem = [System.Runtime.InteropServices.RuntimeInformation]::OSDescription
    processArchitecture = [System.Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture.ToString()
    powershell = $PSVersionTable.PSVersion.ToString(); timezoneId = [TimeZoneInfo]::Local.Id
    captureUtc = $started.ToString('o'); captureLocal = $started.ToLocalTime().ToString('o')
    sdk = $sdk.stdout.Trim(); globalJsonPresent = Test-Path -LiteralPath (Join-Path $repository 'global.json')
    configuration = $Configuration
})

$restore = Save-Command 'restore' 'dotnet' @('restore', 'SqlXmlAnalyzer.sln', '--nologo')
$build = Save-Command 'build' 'dotnet' @('build', 'SqlXmlAnalyzer.sln', '--no-restore', '-t:Rebuild', '-m:1', '-warnaserror', '--configuration', $Configuration, '--nologo')
$test = $null
$trxRelative = 'test-output/baseline.trx'
$trxPath = Join-Path $runDirectory $trxRelative
if ($restore.exitCode -eq 0 -and $build.exitCode -eq 0) {
    $test = Save-Command 'test' 'dotnet' @('test', 'SqlXmlAnalyzer.Tests/SqlXmlAnalyzer.Tests.csproj', '--no-build', '--no-restore', '--configuration', $Configuration, '--nologo', '--logger', 'trx;LogFileName=baseline.trx', '--results-directory', (Join-Path $runDirectory 'test-output'), '--blame-hang', '--blame-hang-timeout', '120s')
}
$null = Save-Command 'resolved-packages' 'dotnet' @('list', 'SqlXmlAnalyzer.sln', 'package', '--include-transitive', '--format', 'json')

# Freeze real process stdout/stderr independently; only use freshly built matching binaries.
$cliResults = [System.Collections.Generic.List[object]]::new()
if ($restore.exitCode -eq 0 -and $build.exitCode -eq 0) {
    $cli = "SqlXmlAnalyzer.CLI/bin/$Configuration/net8.0/SqlXmlAnalyzer.CLI.dll"
    $fixture = 'SqlXmlAnalyzer.Tests/TestData/Compatibility'
    $cases = @(
        @{ name = 'scan'; arguments = @('--path', "$fixture/plan.sqlplan", '--format', 'json'); expected = 0; json = $true },
        @{ name = 'read'; arguments = @('read', "$fixture/plan.sqlplan"); expected = 0; json = $true },
        @{ name = 'refactor'; arguments = @('refactor', "$fixture/query.sql", '--format', 'json'); expected = 0; json = $true },
        @{ name = 'threshold'; arguments = @('--path', "$fixture/plan.sqlplan", '--max-cost', '0.5', '--format', 'json'); expected = 1; json = $true },
        @{ name = 'usage'; arguments = @('--unknown-option'); expected = 2; json = $false }
    )
    foreach ($case in $cases) {
        $result = Save-Command "cli-$($case.name)" 'dotnet' (@($cli) + $case.arguments)
        $jsonValid = $null
        if ($case.json) {
            try { $null = ConvertFrom-Json -InputObject $result.stdout -ErrorAction Stop; $jsonValid = -not [string]::IsNullOrWhiteSpace($result.stdout) }
            catch { $jsonValid = $false }
        }
        $cliResults.Add([pscustomobject]@{ case = $case.name; expectedExitCode = $case.expected
            actualExitCode = $result.exitCode; jsonRequired = $case.json; jsonValid = $jsonValid
            passed = $result.exitCode -eq $case.expected -and (-not $case.json -or $jsonValid) })
    }
    $binaryPaths = @("SqlXmlAnalyzer.CLI/bin/$Configuration/net8.0/SqlXmlAnalyzer.CLI.dll",
        "SqlXmlAnalyzer.Core/bin/$Configuration/net8.0/SqlXmlAnalyzer.Core.dll",
        "bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.dll",
        "SqlXmlAnalyzer.Tests/bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.Tests.dll")
    Write-JsonArtifact 'binary-manifest.json' @($binaryPaths | ForEach-Object {
        $path = Join-Path $repository $_
        [pscustomobject]@{ path = $_; bytes = (Get-Item -LiteralPath $path).Length; sha256 = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash }
    })
}
Write-JsonArtifact 'cli-results.json' $cliResults.ToArray()

$testSummary = $null
$failures = @()
if (Test-Path -LiteralPath $trxPath) {
    $artifacts.Add($trxRelative)
    # Preserve raw bytes locally and provide a lossless, Git-sized transport copy.
    $raw = [System.IO.File]::OpenRead($trxPath)
    $packed = [System.IO.File]::Open($trxPath + '.gz', [System.IO.FileMode]::CreateNew, [System.IO.FileAccess]::Write)
    $gzip = [System.IO.Compression.GZipStream]::new($packed, [System.IO.Compression.CompressionLevel]::Optimal)
    try { $raw.CopyTo($gzip) }
    finally { $gzip.Dispose(); $packed.Dispose(); $raw.Dispose() }
    $artifacts.Add($trxRelative + '.gz')
    $settings = [System.Xml.XmlReaderSettings]::new()
    $settings.DtdProcessing = [System.Xml.DtdProcessing]::Prohibit
    $settings.XmlResolver = $null
    $reader = [System.Xml.XmlReader]::Create($trxPath, $settings)
    try {
        $trx = [System.Xml.XmlDocument]::new()
        $trx.XmlResolver = $null
        $trx.Load($reader)
    } finally { $reader.Dispose() }
    $counters = $trx.SelectSingleNode('//*[local-name()="Counters"]')
    $testSummary = [ordered]@{}
    foreach ($attribute in $counters.Attributes) { $testSummary[$attribute.Name] = [int]$attribute.Value }
    $failures = @($trx.SelectNodes('//*[local-name()="UnitTestResult" and @outcome!="Passed"]') | ForEach-Object {
        [pscustomobject]@{ testName = $_.GetAttribute('testName'); outcome = $_.GetAttribute('outcome'); detail = $_.InnerText }
    })
}
Write-JsonArtifact 'test-nonpassed.json' $failures

$drift = @(
    foreach ($entry in $manifest) {
        $absolute = Join-Path $repository $entry.path
        $currentHash = if (Test-Path -LiteralPath $absolute -PathType Leaf) { (Get-FileHash -LiteralPath $absolute -Algorithm SHA256).Hash } else { $null }
        if ($entry.sha256 -ne $currentHash) { [pscustomobject]@{ path = $entry.path; before = $entry.sha256; after = $currentHash } }
    }
)
$afterPaths = @(@(Get-PathLines (Get-GitText @('ls-files'))) + @(Get-PathLines (Get-GitText @('ls-files', '--others', '--exclude-standard'))) | Where-Object { Test-InScope $_ } | Sort-Object -Unique)
$pathDrift = @(Compare-Object $inputPaths $afterPaths | Select-Object InputObject, SideIndicator)
$headAfter = (Get-GitText @('rev-parse', 'HEAD')).Trim()
$indexAfter = Get-GitText @('ls-files', '--stage')
Write-JsonArtifact 'input-drift.json' $drift
Write-JsonArtifact 'input-path-drift.json' $pathDrift
Write-Artifact 'git-status-after.txt' (Get-GitText @('status', '--short', '--untracked-files=all'))
Write-JsonArtifact 'commands.json' $commands.ToArray()
$buildCounts = @([regex]::Matches($build.stdout, '(?m)^\s*(\d+)\s*(?:个警告|Warning\(s\)|个错误|Error\(s\))\s*$') | ForEach-Object { [int]$_.Groups[1].Value })
$summary = [ordered]@{
    schemaVersion = 1; step = 'G0'; runId = "$runId-$Configuration"; head = $head; configuration = $Configuration
    sourceTree = (Get-GitText @('rev-parse', 'HEAD^{tree}')).Trim()
    startedUtc = $started.ToString('o'); finishedUtc = [DateTimeOffset]::UtcNow.ToString('o')
    trackedInScope = $tracked.Count; untrackedInScope = $untracked.Count; sourceFileCount = $sourcePaths.Count
    trackedCsXamlCsprojCount = @($tracked | Where-Object { $_ -match '\.(cs|xaml|csproj)$' }).Count
    fixtureCount = $fixturePaths.Count; configurationFileCount = $configPaths.Count; inputCount = $manifest.Count
    sdk = $sdk.stdout.Trim(); restoreExitCode = $restore.exitCode; buildExitCode = $build.exitCode
    buildWarnings = $(if ($buildCounts.Count -ge 2) { $buildCounts[-2] } else { $null })
    buildErrors = $(if ($buildCounts.Count -ge 2) { $buildCounts[-1] } else { $null })
    testExitCode = $(if ($null -ne $test) { $test.exitCode } else { $null }); testCounters = $testSummary
    inputDriftCount = $drift.Count; inputPathDriftCount = $pathDrift.Count
    headUnchanged = $headAfter -eq $head; indexUnchanged = $indexAfter -eq [System.IO.File]::ReadAllText((Join-Path $runDirectory 'git-index.txt'))
    cliCases = $cliResults.Count; cliPassed = @($cliResults | Where-Object passed).Count
    enhancementDatabaseAcceptancePerformed = $false; wpfVisualTestPerformed = $false; coverageGenerated = $false
    realCrashDebuggerAcceptancePerformed = $false
    note = 'Baseline evidence only; existing full suite includes its own integration tests and native self-dump regression. No new database/crash acceptance, remediation, publishing, commit, or tag performed.'
}
Write-JsonArtifact 'summary.json' $summary
$artifactManifest = @($artifacts | Sort-Object -Unique | ForEach-Object {
    $artifactPath = Join-Path $runDirectory $_
    [pscustomobject]@{ path = $_; bytes = (Get-Item -LiteralPath $artifactPath).Length; sha256 = (Get-FileHash -LiteralPath $artifactPath -Algorithm SHA256).Hash }
})
Write-JsonArtifact 'artifact-manifest.json' $artifactManifest
Write-Host "Baseline saved: $runDirectory"
$summary | ConvertTo-Json -Depth 10
if ($restore.exitCode -ne 0 -or $build.exitCode -ne 0 -or $null -eq $test -or $test.exitCode -ne 0 -or
    $null -eq $testSummary -or $testSummary.total -le 0 -or $testSummary.passed -ne $testSummary.total -or
    $summary.buildWarnings -ne 0 -or $summary.buildErrors -ne 0 -or
    $summary.cliCases -ne 5 -or $summary.cliPassed -ne 5 -or
    @($commands | Where-Object { $_.name -notlike 'cli-*' -and $_.exitCode -ne 0 }).Count -ne 0 -or
    $drift.Count -ne 0 -or $pathDrift.Count -ne 0 -or -not $summary.headUnchanged -or -not $summary.indexUnchanged) { exit 1 }
