#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
. (Join-Path $PSScriptRoot 'Run-CrashAcceptance.ps1') -Configuration $Configuration -FunctionsOnly
Write-ReliabilityStarted $summaryRoot 'layout'
[void][IO.Directory]::CreateDirectory($privateRoot)
$results = @(); $testedFiles = @(); $caseBindings = @()
foreach ($mode in @('rid','artifacts-output')) {
    $project = Join-Path $repository 'SqlXmlAnalyzer.CLI/SqlXmlAnalyzer.CLI.csproj'
    $properties = @("-p:Configuration=$Configuration",'-p:RuntimeIdentifier=win-x64')
    if ($mode -eq 'artifacts-output') {
        $properties += @('-p:UseArtifactsOutput=true',('-p:ArtifactsPath=' + (Join-Path $repository ".tmp.enh-build-layout/$run")))
    }
    $child = Start-Captured 'dotnet' (@('build',$project,'-warnaserror','-m:1') + $properties)
    try { $code = Finish-Captured $child (Join-Path $summaryRoot $mode) 300 } finally { $child.process.Dispose() }
    if ($code -ne 0) { throw "$mode build failed." }
    $target = (& dotnet msbuild $project @properties -getProperty:TargetPath).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve application output.' }
    $directory = Split-Path $target
    $exe = [IO.Path]::ChangeExtension($target,'.exe')
    $helper = Join-Path $directory 'CrashHost/SqlXmlAnalyzer.CrashHost.exe'
    $testedFiles += @($exe,$target,(Join-Path $directory 'SqlXmlAnalyzer.Core.dll'))
    $testedFiles += @(Get-ChildItem -LiteralPath (Join-Path $directory 'CrashHost') -File | ForEach-Object FullName)
    $caseBindings += Get-ReliabilityBinding $Configuration @($testedFiles | ForEach-Object {[IO.Path]::GetRelativePath($repository,$_).Replace('\','/')})
    $child = Start-Captured $exe @('read',(Join-Path $privateRoot 'missing.sqlplan'))
    try { $code = Finish-Captured $child (Join-Path $privateRoot $mode) } finally { $child.process.Dispose() }
    $stderr = Get-Content (Join-Path $privateRoot "$mode.stderr.txt") -Raw
    $passed = $code -ne 0 -and (Test-Path $helper) -and $stderr -notmatch 'CRASH_HELPER_UNAVAILABLE' -and
        (Get-FileHash (Join-Path $directory 'SqlXmlAnalyzer.Core.dll')).Hash -eq (Get-FileHash (Join-Path $directory 'CrashHost/SqlXmlAnalyzer.Core.dll')).Hash
    $results += @{mode=$mode;status=$(if($passed){'Passed'}else{'Failed'});exitCode=$code}
    Write-Host "$Configuration build layout $mode : $($results[-1].status)"
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
foreach ($caseBinding in $caseBindings) { Assert-ReliabilityBinding $caseBinding $Configuration }
$binding = Get-ReliabilityBinding $Configuration @($testedFiles | ForEach-Object {[IO.Path]::GetRelativePath($repository,$_).Replace('\','/')})
@{schemaVersion=2;binding=$binding;cases=$results} | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $summaryRoot 'layout-acceptance.json') -Encoding utf8
if(@($results | Where-Object status -ne 'Passed').Count){exit 1}
