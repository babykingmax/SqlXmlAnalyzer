#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [string[]]$PackageSources = @(),
    [string]$CandidateDirectory, [string]$CandidateArtifactsPath)
. (Join-Path $PSScriptRoot 'Run-CrashAcceptance.ps1') -Configuration $Configuration -FunctionsOnly
Write-ReliabilityStarted $summaryRoot 'publish'
$output = Join-Path $repository ".tmp.enh-publish/$run"
$products = if ($CandidateDirectory) { [IO.Path]::GetFullPath($CandidateDirectory) } else { $output }
# CrashHost requires an exact Core module identity. A separately compiled probe has
# a different MVID when generated source paths differ, even for identical source.
$buildArtifacts = Join-Path $repository ".tmp.enh-publish-build/$run"
if ($CandidateDirectory) {
    if (!$CandidateArtifactsPath -or !(Test-Path -LiteralPath (Join-Path $CandidateArtifactsPath "obj/SqlXmlAnalyzer.Core/$($Configuration.ToLowerInvariant())/SqlXmlAnalyzer.Core.GlobalUsings.g.cs") -PathType Leaf)) {
        throw 'Candidate diagnostics require the retained artifacts directory from the candidate build.'
    }
    $buildArtifacts = [IO.Path]::GetFullPath($CandidateArtifactsPath)
}
[void][IO.Directory]::CreateDirectory($privateRoot)
$results = @()
$projects = @(
    @{name='cli';project='SqlXmlAnalyzer.CLI/SqlXmlAnalyzer.CLI.csproj';exe='SqlXmlAnalyzer.CLI.exe'},
    @{name='gui';project='SqlXmlAnalyzer.csproj';exe='SqlXmlAnalyzer.exe'},
    @{name='probe';project='src/SqlXmlAnalyzer.CrashProbe/SqlXmlAnalyzer.CrashProbe.csproj';exe='SqlXmlAnalyzer.CrashProbe.exe'})
foreach ($project in $projects) {
    if ($CandidateDirectory -and $project.name -ne 'probe') { continue }
    $arguments = @('publish', (Join-Path $repository $project.project), '-c', $Configuration, '-r', 'win-x64', '--self-contained', 'true',
        '-p:PublishSingleFile=true','-p:IncludeNativeLibrariesForSelfExtract=true','-p:PublishReadyToRun=true',
        '-p:UseArtifactsOutput=true',('-p:ArtifactsPath=' + $buildArtifacts),
        '-warnaserror','-m:1','-o',(Join-Path $output $project.name))
    if ($PackageSources.Count) {
        foreach ($source in $PackageSources) { $arguments += @('--source', $source) }
        # Offline packaging does not claim to replace the separate dependency vulnerability audit.
        $arguments += '-p:NuGetAudit=false'
    }
    $child = Start-Captured 'dotnet' $arguments
    try { $code = Finish-Captured $child (Join-Path $summaryRoot ('publish-' + $project.name)) 600 }
    finally { $child.process.Dispose() }
    if ($code -ne 0) { throw "Publish failed for $($project.name); see retained build output." }
}
$publishedProbe = Join-Path $output 'probe/SqlXmlAnalyzer.CrashProbe.exe'
Assert-ReliabilityBinding $evidenceBinding $Configuration
$publishedFiles = @($publishedProbe)
foreach ($app in $projects | Where-Object name -ne 'probe') {
    $publishedFiles += Join-Path $products "$($app.name)/$($app.exe)"
    $publishedFiles += @(Get-ChildItem -LiteralPath (Join-Path $products "$($app.name)/CrashHost") -File | ForEach-Object FullName)
}
$evidenceBinding = Get-ReliabilityBinding $Configuration @($publishedFiles | ForEach-Object { [IO.Path]::GetRelativePath($repository, $_).Replace('\','/') })
foreach ($app in $projects | Where-Object name -ne 'probe') {
    $appPath = Join-Path $products "$($app.name)/$($app.exe)"
    $helper = Join-Path $products "$($app.name)/CrashHost/SqlXmlAnalyzer.CrashHost.exe"
    $helperPresent = Test-Path -LiteralPath $helper
    $argsForApp = if ($app.name -eq 'gui') { @('--analyze', (Join-Path $privateRoot 'missing.sqlplan')) } else { @('read', (Join-Path $privateRoot 'missing.sqlplan')) }
    $child = Start-Captured $appPath $argsForApp
    try { $code = Finish-Captured $child (Join-Path $privateRoot $app.name) }
    finally { $child.process.Dispose() }
    $stderr = Get-Content (Join-Path $privateRoot ($app.name + '.stderr.txt')) -Raw
    $stdout = Get-Content (Join-Path $privateRoot ($app.name + '.stdout.txt')) -Raw
    $protocol = $true
    if ($app.name -eq 'cli') { try { $null = $stdout | ConvertFrom-Json -ErrorAction Stop } catch { $protocol = $false } }
    $passed = $code -ne 0 -and $helperPresent -and $stderr -notmatch 'CRASH_HELPER_UNAVAILABLE' -and $protocol
    $results += @{mode=($app.name+'-product-startup');status=$(if($passed){'Passed'}else{'Failed'});exitCode=$code;appSha256=(Get-FileHash $appPath).Hash;helperSha256=(Get-FileHash $helper).Hash}
    foreach ($mode in @('managed','failfast','stack','native','wpf')) {
        $directory = Join-Path $privateRoot ($app.name + '-' + $mode)
        [void][IO.Directory]::CreateDirectory($directory)
        $child = $null; $inspection = $null
        try {
            $child = Start-Captured $publishedProbe @($mode, $directory, $helper)
            Wait-File (Join-Path $directory 'probe.ready') $child.process
            $incident = Get-Content (Join-Path $directory 'session-path.txt') -Raw
            [IO.File]::WriteAllText((Join-Path $directory 'go'),'go')
            $code = Finish-Captured $child (Join-Path $directory 'probe')
            $timer = [Diagnostics.Stopwatch]::StartNew()
            $capturePath = Join-Path $incident 'capture.json'
            do {
                Start-Sleep -Milliseconds 100
                $capture = if (Test-Path $capturePath) {Get-Content $capturePath -Raw | ConvertFrom-Json} else {$null}
            } while ($capture.DumpStatus -ne 'Captured' -and $timer.Elapsed.TotalSeconds -lt 10)
            $dump = Join-Path $incident 'process.dmp'
            $inspection = Start-Captured $debugger @('-y',(Join-Path $output 'probe'),'-z',$dump,'-c','~*k; lm; lmv m SqlXmlAnalyzer_CrashProbe; x SqlXmlAnalyzer_CrashProbe!*MetaDataGetDispenser*; q')
            $debuggerCode = Finish-Captured $inspection (Join-Path $directory 'debugger')
            $text = Get-Content (Join-Path $directory 'debugger.stdout.txt') -Raw
            # Single-file runtime exports can live in the executable, without a separate coreclr module.
            $passed = $code -ne 0 -and $capture.DumpStatus -eq 'Captured' -and $debuggerCode -eq 0 -and $text -match 'Child-SP' -and $text -match 'coreclr|SqlXmlAnalyzer_CrashProbe!MetaDataGetDispenser'
            $results += @{mode=($app.name+'-'+$mode);status=$(if($passed){'Passed'}else{'Failed'});exitCode=$code;privateEvidence=$directory
                dumpSha256=(Get-FileHash $dump).Hash;debuggerSha256=(Get-FileHash (Join-Path $directory 'debugger.stdout.txt')).Hash;captureMode=$capture.CaptureMode}
        }
        catch { $results += @{mode=($app.name+'-'+$mode);status='Failed';error=$_.Exception.Message;privateEvidence=$directory} }
        finally { foreach($process in @($child,$inspection)){if($null -ne $process){if(-not $process.process.HasExited){$process.process.Kill($true)};$process.process.Dispose()}} }
        Write-Host "$Configuration published $($results[-1].mode) : $($results[-1].status)"
    }
}
Assert-ReliabilityBinding $evidenceBinding $Configuration
@{schemaVersion=2;binding=$evidenceBinding;task='ENH-F06';configuration=$Configuration;selfContained=$true;singleFile=$true;readyToRun=$true;packageSources=$PackageSources
    dependencyAuditPerformed=$false;probeSha256=(Get-FileHash $publishedProbe).Hash;cases=$results} | ConvertTo-Json -Depth 7 |
    Set-Content (Join-Path $summaryRoot 'publish-acceptance.json') -Encoding utf8
Write-Host "Evidence: $summaryRoot"
if(@($results | Where-Object status -ne 'Passed').Count){exit 1}
exit 0
