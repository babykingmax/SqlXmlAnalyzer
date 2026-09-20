#requires -Version 7.4
param([string]$PreviousBundle = 'publish/imp30-rc1',
    [string]$PreviousManifestSha256 = '63CD4E762C4C5181209F9CB1EAE9A2B3D169A8EFBD87510509807C3C4C652954')
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../../..").Path
Set-Location -LiteralPath $repository
$run = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ') + '-' + [guid]::NewGuid().ToString('N').Substring(0,8)
$output = Join-Path $PSScriptRoot "runs/$run"
$private = Join-Path $repository ".tmp.g5-$run"
$candidate = Join-Path $repository "publish/enh-g5-$run"
[void][IO.Directory]::CreateDirectory($output)
[void][IO.Directory]::CreateDirectory($private)
@{run=$run;output=$output;private=$private;candidate=$candidate;previous=$PreviousBundle;previousManifestSha256=$PreviousManifestSha256} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'started.json')
Write-Host "G5 output: $output"
@{os=[Runtime.InteropServices.RuntimeInformation]::OSDescription;architecture=[Runtime.InteropServices.RuntimeInformation]::OSArchitecture.ToString();
    powershell=$PSVersionTable.PSVersion.ToString();dotnet=(& dotnet --version);commit=(& git rev-parse HEAD);utc=[DateTime]::UtcNow.ToString('O')} |
    ConvertTo-Json | Set-Content -LiteralPath (Join-Path $output 'environment.json')
# Build in a separate process before loading the diagnostic Core assembly.
& pwsh -NoProfile -File DOCS/verification/IMP-29/Run-BuildTests.ps1 -OutputDirectory (Join-Path $output 'build')
if ($LASTEXITCODE -ne 0) { throw 'G5 full build/tests failed; see build evidence.' }
$build = Join-Path $output 'build/build-evidence.json'
. "$repository/DOCS/verification/IMP-29/AcceptanceEvidence.ps1"
. "$repository/DOCS/verification/IMP-30/ReleaseTools.ps1"
. "$PSScriptRoot/G5Evidence.ps1"
[void][Reflection.Assembly]::LoadFrom("$repository/bin/Release/net8.0-windows/SqlXmlAnalyzer.Core.dll")
$code = [SqlXmlAnalyzer.Core.Release.ReleaseOperation]::Run([Action]{
    $context = Start-AcceptanceStage $repository $build
    $staging = Join-Path $output 'pending'
    [void][IO.Directory]::CreateDirectory($staging)
    $boundResults = @()
    $previousPath = Resolve-ReleasePath $PreviousBundle
    $previous = [SqlXmlAnalyzer.Core.Release.ReleaseBundle]::Verify($previousPath,$PreviousManifestSha256)
    # Preserve a verified, genuinely older package; never relabel the current candidate as old.
    $recovery = Join-Path $private 'previous'
    [SqlXmlAnalyzer.Core.Diagnostics.DiagnosticFileAccess]::CreatePrivateDirectory($recovery)
    foreach ($file in $previous.Files) {
        $target = Join-Path $recovery $file.Path
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($target))
        [IO.File]::Copy((Join-Path $previousPath $file.Path),$target,$false)
    }
    [IO.File]::Copy((Join-Path $previousPath 'bundle-manifest.json'),(Join-Path $recovery 'origin-manifest.json'),$false)
    $previousHash = [SqlXmlAnalyzer.Core.Release.ReleaseBundle]::Seal($recovery,('previous-' + $previous.Id),'recovery')
    Invoke-ReleaseProcess pwsh @('-NoProfile','-File',"$repository/publish.ps1",'-ReleaseStage','enh-g5','-BuildEvidence',$build,'-OutputDirectory',$candidate) $repository (Join-Path $output 'publish') 1800 | Out-Null
    $publishLine = [IO.File]::ReadAllLines((Join-Path $output 'publish.stdout.txt')) | Where-Object { $_.StartsWith('Evidence: ') } | Select-Object -Last 1
    if (!$publishLine) { throw [IO.InvalidDataException]::new('Missing candidate build artifacts evidence.') }
    $candidateArtifacts = Join-Path $publishLine.Substring(10).Trim() 'build'
    $boundResults += @(Import-G5Stage $publishLine.Substring(10).Trim() $staging 'publish' $context.BuildSha256 @('candidate/bundle-manifest.json'))
    $hash = [SqlXmlAnalyzer.Core.Release.ReleaseBundle]::Hash((Join-Path $candidate 'bundle-manifest.json'))
    $identity = Assert-ReleaseCandidate $candidate $hash $context.BuildSha256
    $rollback = Join-Path $private 'rollback'
    Invoke-ReleaseProcess pwsh @('-NoProfile','-File',"$repository/DOCS/verification/IMP-30/Run-RollbackDrill.ps1",'-Candidate',$candidate,'-CandidateManifestSha256',$hash,
        '-PreviousBundle',$recovery,'-PreviousManifestSha256',$previousHash,'-BuildEvidence',$build,'-OutputDirectory',$rollback) $repository (Join-Path $output 'rollback') 300 | Out-Null
    $restored = Read-EvidenceJson (Join-Path $rollback 'verification.json')
    $boundResults += @(Import-G5Stage $rollback $staging 'rollback' $context.BuildSha256 @('inputs.json','verification.json','restored/bundle-manifest.json'))
    $session = Join-Path $private 'sessions'
    Invoke-ReleaseProcess pwsh @('-NoProfile','-File',"$repository/DOCS/verification/IMP-30/Run-SessionHook.ps1",'-Candidate',$candidate,'-CandidateManifestSha256',$hash,
        '-Restored',(Join-Path $rollback 'restored'),'-RestoredManifestSha256',$restored.BackupManifestSha256,'-BuildEvidence',$build,'-OutputDirectory',$session) $repository (Join-Path $output 'sessions') 300 | Out-Null
    $boundResults += @(Import-G5Stage $session $staging 'sessions' $context.BuildSha256 @('inputs.json','candidate.json','restored.json'))
    $published = @()
    $archiveFixture = Get-ChildItem -LiteralPath "$repository/DOCS/verification/ENH-C/review-hardening/live-sql2019" -Filter 'complete-*.sqlexperiment' -File | Select-Object -First 1 -ExpandProperty FullName
    if (!$archiveFixture) { throw [IO.InvalidDataException]::new('Retain a real C-stage archive for compatibility validation.') }
    $compatibility = Join-Path $private 'compatibility'
    Invoke-ReleaseProcess pwsh @('-NoProfile','-File',"$PSScriptRoot/Run-Compatibility.ps1",'-Candidate',(Join-Path $candidate 'gui/SqlXmlAnalyzer.exe'),
        '-Restored',$restored.RestoredGui,'-Archive',$archiveFixture,'-BuildEvidence',$build,'-Output',$compatibility) $repository (Join-Path $output 'compatibility') 300 | Out-Null
    $boundResults += @(Import-G5Stage $compatibility $staging 'compatibility' $context.BuildSha256 @('inputs.json','candidate.json','restored.json'))
    foreach ($configuration in 'Debug','Release') {
        $arguments = @('-NoProfile','-File',"$repository/DOCS/verification/enhancement/Run-PublishAcceptance.ps1",'-Configuration',$configuration)
        if ($configuration -eq 'Release') { $arguments += @('-CandidateDirectory',$candidate,'-CandidateArtifactsPath',$candidateArtifacts) }
        $prefix = Join-Path $output "package-$configuration"
        Invoke-ReleaseProcess pwsh $arguments $repository $prefix 1800 | Out-Null
        $line = [IO.File]::ReadAllLines($prefix + '.stdout.txt') | Where-Object { $_.StartsWith('Evidence: ') } | Select-Object -Last 1
        if (!$line) { throw [IO.InvalidDataException]::new('Missing package diagnostic evidence.') }
        $evidencePath = Join-Path $line.Substring(10).Trim() 'publish-acceptance.json'
        $evidence = Read-EvidenceJson $evidencePath
        if (@($evidence.cases).Count -ne 12 -or @($evidence.cases | Where-Object status -ne 'Passed').Count) { throw [IO.InvalidDataException]::new('Published diagnostics failed.') }
        $name = 'package-' + $configuration.ToLowerInvariant()
        $record = Get-EvidenceHash (Split-Path $evidencePath) 'publish-acceptance.json'
        Copy-G5EvidenceFile (Split-Path $evidencePath) (Join-Path $staging "evidence/$name") $record
        $relative = "evidence/$name/publish-acceptance.json"
        $boundResults += [pscustomobject]@{Path=$relative;Bytes=$record.Bytes;Sha256=$record.Sha256}
        $published += @{configuration=$configuration;evidence=$relative;originalEvidence=$evidencePath;sha256=$record.Sha256;cases=12}
    }
    $zip = $candidate + '.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($candidate,$zip)
    $expanded = Join-Path $private 'zip-verified'
    [IO.Compression.ZipFile]::ExtractToDirectory($zip,$expanded)
    $manifest = [SqlXmlAnalyzer.Core.Release.ReleaseBundle]::Verify($expanded,$hash)
    $null = Assert-ReleaseCandidate $candidate $hash $context.BuildSha256
    $null = [SqlXmlAnalyzer.Core.Release.ReleaseBundle]::Verify($previousPath,$PreviousManifestSha256)
    $verification = [ordered]@{
        Gate='G5';Passed=$true;Scope='Windows x64 local A/B/C stage package; no signing or public distribution';Candidate=$identity
        Previous=@{Path=$previousPath;Id=$previous.Id;ManifestSha256=$PreviousManifestSha256};Rollback=$restored;SessionEvidence='evidence/sessions'
        CompatibilityEvidence='evidence/compatibility';PackagedDiagnostics=$published;Archive=@{Path=$zip;Sha256=(Get-FileHash -LiteralPath $zip).Hash;Files=$manifest.Files.Count;ReopenedAndVerified=$true}
        Logging='Debug: DEBUG/WARN/ERROR/CRITICAL; Release: ERROR/CRITICAL';ApprovedForDistribution=$false
    }
    $results = @('environment.json') + @(Get-ReleaseProcessEvidence @('publish','rollback','sessions','compatibility','package-Debug','package-Release'))
    foreach ($result in $results) {
        $record = Get-EvidenceHash $output $result
        Copy-G5EvidenceFile $output $staging $record
        $boundResults += $record
    }
    $completed = Complete-G5Acceptance $context $output $verification $boundResults
    Write-Host "G5 passed in declared scope: $completed"
},$output)
exit $code
