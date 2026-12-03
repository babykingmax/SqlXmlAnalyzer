#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [string]$ArtifactsPath)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path (Join-Path $PSScriptRoot '../../..')).Path
. (Join-Path $PSScriptRoot 'ReliabilityEvidence.ps1')
$run = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + $Configuration
$summaryRoot = Join-Path $PSScriptRoot "G2/$run"
$privateRoot = Join-Path $env:LOCALAPPDATA "SqlXmlAnalyzer/offline-acceptance/$run"
$runtime = Join-Path $privateRoot 'runtime'
foreach ($path in @($summaryRoot,$privateRoot,$runtime)) { [void][IO.Directory]::CreateDirectory($path) }
function Resolve-OfflineArtifact([string]$Project,[string]$File,[string]$Default) {
    if (-not $ArtifactsPath) { return (Resolve-Path -LiteralPath (Join-Path $repository $Default)).Path }
    $projectDirectory = Join-Path ([IO.Path]::GetFullPath($ArtifactsPath)) "bin/$Project"
    $matches = @(Get-ChildItem -LiteralPath $projectDirectory -Directory | Where-Object { $_.Name -like "$($Configuration.ToLowerInvariant())*" } |
        ForEach-Object { Join-Path $_.FullName $File } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf })
    if ($matches.Count -ne 1) { throw "Cannot resolve exactly one artifact for $Project/$File in $projectDirectory" }
    return $matches[0]
}
$product = Resolve-OfflineArtifact 'SqlXmlAnalyzer' 'SqlXmlAnalyzer.dll' "bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.dll"
$probe = Resolve-OfflineArtifact 'SqlXmlAnalyzer.CrashProbe' 'SqlXmlAnalyzer.CrashProbe.dll' "src/SqlXmlAnalyzer.CrashProbe/bin/$Configuration/net8.0-windows/SqlXmlAnalyzer.CrashProbe.dll"
$helper = Resolve-OfflineArtifact 'SqlXmlAnalyzer.CrashHost' 'SqlXmlAnalyzer.CrashHost.exe' "src/SqlXmlAnalyzer.CrashHost/bin/$Configuration/net8.0/SqlXmlAnalyzer.CrashHost.exe"
$binaryPaths = @(@((Split-Path $product),(Split-Path $probe),(Split-Path $helper)) | Sort-Object -Unique | ForEach-Object {
    Get-ChildItem -LiteralPath $_ -File | Where-Object { $_.Name -match '^SqlXmlAnalyzer.*\.(dll|exe)$' } | ForEach-Object { [IO.Path]::GetRelativePath($repository,$_.FullName).Replace('\','/') }
})
$binding = Get-ReliabilityBinding $Configuration $binaryPaths
@{kind='offline-workspace';startedUtc=[DateTimeOffset]::UtcNow.ToString('o');binding=$binding} | ConvertTo-Json -Depth 8 |
    Set-Content -LiteralPath (Join-Path $summaryRoot 'offline-workspace-started.json') -Encoding utf8
# Copy only top-level probe runtime files. The original binaries remain immutable;
# AppContext configuration and every writable application artifact stay private.
Get-ChildItem -LiteralPath (Split-Path $probe) -File | ForEach-Object { Copy-Item -LiteralPath $_.FullName -Destination $runtime }
$runtimeBinaries = @(Get-ChildItem -LiteralPath $runtime -File | Where-Object { $_.Name -match '^SqlXmlAnalyzer.*\.(dll|exe)$' } | ForEach-Object {
    $actualHash = (Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash
    $sourceFile = Join-Path (Split-Path $probe) $_.Name
    if ($actualHash -ne (Get-FileHash -LiteralPath $sourceFile -Algorithm SHA256).Hash) { throw "Runtime copy differs from compiled artifact: $($_.Name)" }
    @{path=$_.FullName;sha256=$actualHash;sourcePath=$sourceFile}
})
$configurationFile = Join-Path (Split-Path $product) 'RuleConfiguration.json'
if (Test-Path -LiteralPath $configurationFile) { Copy-Item -LiteralPath $configurationFile -Destination (Join-Path $runtime 'RuleConfiguration.json') }
Copy-Item -LiteralPath (Join-Path $repository 'SqlXmlAnalyzer.Tests/TestData/Enhancement_OfflineWorkspace.sqlplan') -Destination (Join-Path $privateRoot 'offline-workspace.sqlplan')
[IO.File]::WriteAllText((Join-Path $privateRoot 'product-path.txt'), $product)
$process = $null; $result = $null; $failure = $null; $exitCode = $null
try {
    $info = [Diagnostics.ProcessStartInfo]::new('dotnet')
    $info.WorkingDirectory = $privateRoot; $info.UseShellExecute = $false; $info.CreateNoWindow = $true
    $info.RedirectStandardOutput = $true; $info.RedirectStandardError = $true
    foreach ($argument in @((Join-Path $runtime 'SqlXmlAnalyzer.CrashProbe.dll'),'offline-workspace',$privateRoot,$helper)) { $info.ArgumentList.Add($argument) }
    $process = [Diagnostics.Process]::Start($info)
    $stdout = $process.StandardOutput.ReadToEndAsync(); $stderr = $process.StandardError.ReadToEndAsync()
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path -LiteralPath (Join-Path $privateRoot 'probe.ready'))) {
        if ($timer.Elapsed.TotalSeconds -gt 15 -or $process.HasExited) { throw 'Owned workspace process did not become ready.' }
        Start-Sleep -Milliseconds 50
    }
    [IO.File]::WriteAllText((Join-Path $privateRoot 'go'), 'go')
    if (-not $process.WaitForExit(100000)) { $process.Kill($true); $process.WaitForExit(5000) | Out-Null; throw 'Owned workspace process exceeded 100-second watchdog.' }
    $exitCode = $process.ExitCode
    $result = Get-Content -LiteralPath (Join-Path $privateRoot 'offline-workspace-result.json') -Raw | ConvertFrom-Json
    if ($exitCode -ne 0 -or $result.status -ne 'Passed' -or @($result.steps).Count -ne 4 -or @($result.steps | Where-Object status -ne 'Passed').Count) { throw 'Actual production-window workflow failed; inspect retained result and screenshots.' }
    $display = Get-Content -LiteralPath (Join-Path $privateRoot 'display.json') -Raw | ConvertFrom-Json
    if ($display.Win32Dpi -le 0 -or $display.HumanKeyboardMouseSignoff -or $display.MultiplePhysicalDpiSignoff) { throw 'Invalid runtime display evidence.' }
    foreach ($name in @('01-query-facts.png','02-variant-navigation.png','03-comparison.png','04-redacted-report.png','selected-report.json','offline-workspace-result.json','display.json')) {
        if ((Get-Item -LiteralPath (Join-Path $privateRoot $name)).Length -le 0) { throw "Missing workflow artifact: $name" }
        Copy-Item -LiteralPath (Join-Path $privateRoot $name) -Destination (Join-Path $summaryRoot $name)
    }
    Assert-ReliabilityBinding $binding $Configuration
    foreach ($binary in $runtimeBinaries) {
        if ((Get-FileHash -LiteralPath $binary.path -Algorithm SHA256).Hash -ne $binary.sha256) { throw 'Executed runtime copy changed during acceptance.' }
    }
}
catch { $failure = $_.Exception.Message }
finally {
    if ($null -ne $process) {
        if (-not $process.HasExited) { $process.Kill($true); $process.WaitForExit(5000) | Out-Null }
        [IO.File]::WriteAllText((Join-Path $privateRoot 'process.stdout.txt'), $stdout.GetAwaiter().GetResult())
        [IO.File]::WriteAllText((Join-Path $privateRoot 'process.stderr.txt'), $stderr.GetAwaiter().GetResult())
        $process.Dispose()
    }
}
$artifactHashes = @(Get-ChildItem -LiteralPath $summaryRoot -File | Where-Object Name -ne 'offline-workspace-started.json' |
    ForEach-Object { @{path=$_.Name;sha256=(Get-FileHash -LiteralPath $_.FullName -Algorithm SHA256).Hash;bytes=$_.Length} })
@{schemaVersion=1;configuration=$Configuration;runId=$run;binding=$binding;status=$(if($failure){'Failed'}else{'Passed'});error=$failure;
  exitCode=$exitCode;privateEvidence=$privateRoot;runtimeBinaries=$runtimeBinaries;workflow=$result;artifacts=$artifactHashes;humanKeyboardMouseSignoff=$false;multiplePhysicalDpiSignoff=$false} |
    ConvertTo-Json -Depth 12 | Set-Content -LiteralPath (Join-Path $summaryRoot 'offline-workspace-acceptance.json') -Encoding utf8
Write-Host "Offline workspace evidence: $summaryRoot"
if ($failure) { Write-Error $failure; exit 1 }
