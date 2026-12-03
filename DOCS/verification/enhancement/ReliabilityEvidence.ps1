#requires -Version 7.0
# Shared immutable inputs for reliability execution and collection. No test is run here.
$reliabilityRoot = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
function Write-ReliabilityStarted([string]$Directory, [string]$Kind) {
    @{kind=$Kind;startedUtc=[DateTimeOffset]::UtcNow.ToString('o')} | ConvertTo-Json |
        Set-Content -LiteralPath (Join-Path $Directory "$Kind-started.json") -Encoding utf8
}
function Get-ReliabilitySources {
    $paths = @(git -C $reliabilityRoot -c core.quotepath=false ls-files --cached --others --exclude-standard) | Sort-Object -Unique
    if ($LASTEXITCODE -ne 0) { throw 'Cannot enumerate reliability source inputs.' }
    @($paths | Where-Object {
        $_ -notmatch '(^|/)(\.git|\.vs|bin|obj|backups|publish[^/]*|\.tmp[^/]*)/' -and
        (($_ -notmatch '^DOCS/' -and $_ -match '\.(cs|xaml|csproj|props|targets|sln|json|sqlplan|xdl|sql|resx|xsd|png|ico)$') -or
         $_ -match '^DOCS/verification/enhancement/[^/]+\.ps1$')
    } | ForEach-Object {
        @{ path=$_; sha256=(Get-FileHash -LiteralPath (Join-Path $reliabilityRoot $_) -Algorithm SHA256).Hash }
    })
}
function Get-ReliabilityBinding([string]$Configuration, [string[]]$BinaryPaths = @()) {
    $sources = @(Get-ReliabilitySources)
    $canonical = ($sources | ForEach-Object { $_.path + ':' + $_.sha256 }) -join "`n"
    $sourceHash = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData([Text.Encoding]::UTF8.GetBytes($canonical)))
    if (-not $BinaryPaths.Count) {
        $BinaryPaths = @(
            "src/SqlXmlAnalyzer.CrashHost/bin/$Configuration/net8.0/SqlXmlAnalyzer.CrashHost.exe",
            "src/SqlXmlAnalyzer.CrashHost/bin/$Configuration/net8.0/SqlXmlAnalyzer.CrashHost.dll",
            "src/SqlXmlAnalyzer.CrashHost/bin/$Configuration/net8.0/SqlXmlAnalyzer.Core.dll",
            "src/SqlXmlAnalyzer.CrashProbe/bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.CrashProbe.dll",
            "src/SqlXmlAnalyzer.CrashProbe/bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.Core.dll")
        $testDirectory = Join-Path $reliabilityRoot "SqlXmlAnalyzer.Tests/bin/$Configuration/net8.0-windows"
        $BinaryPaths += @(Get-ChildItem -LiteralPath $testDirectory -File -Filter 'SqlXmlAnalyzer*.dll' | ForEach-Object {
            [IO.Path]::GetRelativePath($reliabilityRoot, $_.FullName).Replace('\','/')
        })
    }
    $binaries = @($BinaryPaths | Sort-Object -Unique | ForEach-Object {
        @{path=$_;sha256=(Get-FileHash -LiteralPath (Join-Path $reliabilityRoot $_) -Algorithm SHA256).Hash}
    })
    @{schemaVersion=2;configuration=$Configuration;sourceCommit=(git -C $reliabilityRoot rev-parse HEAD)
        sourceSha256=$sourceHash;binaries=$binaries}
}
function Assert-ReliabilityBinding($Binding, [string]$Configuration) {
    if ($null -eq $Binding -or $Binding.schemaVersion -ne 2 -or $Binding.configuration -ne $Configuration -or -not $Binding.binaries.Count) {
        throw 'Evidence has no valid execution-time source/binary binding. Rerun the acceptance case.'
    }
    $current = Get-ReliabilityBinding $Configuration @($Binding.binaries | ForEach-Object path)
    if ($Binding.sourceSha256 -ne $current.sourceSha256 -or $Binding.sourceCommit -ne $current.sourceCommit) {
        throw 'Source inputs changed since execution. Rerun the acceptance case.'
    }
    foreach ($binary in $Binding.binaries) {
        $actual = @($current.binaries | Where-Object path -eq $binary.path)
        if ($actual.Count -ne 1 -or $actual[0].sha256 -ne $binary.sha256) { throw "Tested binary changed: $($binary.path)" }
    }
}

function Resolve-ReliabilityTestRun([string]$TestRoot, [string]$Configuration) {
    $started = Get-Content -LiteralPath (Join-Path $TestRoot 'test-started.json') -Raw | ConvertFrom-Json
    if ($started.runId -notmatch '^\d{8}T\d{9}Z-[0-9a-f]{32}$') { throw 'Invalid test run identity.' }
    $runDirectory = Join-Path $TestRoot $started.runId
    $trx = Join-Path $runDirectory ($Configuration.ToLowerInvariant() + '.trx')
    if (-not (Test-Path -LiteralPath $trx -PathType Leaf)) { throw 'Latest test run has no TRX; stale results cannot be reused.' }
    $evidence = Get-Content -LiteralPath (Join-Path $runDirectory 'test-evidence.json') -Raw | ConvertFrom-Json
    if ($evidence.runId -ne $started.runId) { throw 'Test evidence does not belong to the latest started run.' }
    @{runDirectory=$runDirectory;trx=$trx;evidence=$evidence}
}
