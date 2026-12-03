#requires -Version 7.4
param([Parameter(Mandatory)][string]$Candidate, [Parameter(Mandatory)][string]$Restored,
    [Parameter(Mandatory)][string]$Archive, [Parameter(Mandatory)][string]$Output,
    [Parameter(Mandatory)][string]$BuildEvidence)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../../..").Path
. "$repository/DOCS/verification/IMP-30/ReleaseTools.ps1"
. "$repository/DOCS/verification/IMP-29/AcceptanceEvidence.ps1"
[void][Reflection.Assembly]::LoadFrom("$repository/bin/Release/net8.0-windows/SqlXmlAnalyzer.Core.dll")
$Output = [IO.Path]::GetFullPath($Output)
if ([IO.Path]::Exists($Output)) { throw [IO.IOException]::new('Compatibility output must be new.') }
[void][IO.Directory]::CreateDirectory($Output)
$code = [SqlXmlAnalyzer.Core.Release.ReleaseOperation]::Run([Action]{
    $context = Start-AcceptanceStage $repository ([IO.Path]::GetFullPath($BuildEvidence))
    $Candidate = [IO.Path]::GetFullPath($Candidate)
    $Restored = [IO.Path]::GetFullPath($Restored)
    $Archive = [IO.Path]::GetFullPath($Archive)
    $candidateHash = Get-EvidenceFileHash $Candidate
    $restoredHash = Get-EvidenceFileHash $Restored
    $archiveHash = Get-EvidenceFileHash $Archive
    Write-NewEvidenceJson (Join-Path $Output 'inputs.json') @{Candidate=$Candidate;CandidateSha256=$candidateHash;Restored=$Restored;RestoredSha256=$restoredHash;Archive=$Archive;ArchiveSha256=$archiveHash}
    $hostPath = Join-Path $Output 'hook'
    [void][IO.Directory]::CreateDirectory($hostPath)
    Copy-Item -LiteralPath "$PSScriptRoot/CompatibilityHook.cs.txt" -Destination (Join-Path $hostPath 'Hook.cs')
    '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup></Project>' | Set-Content -LiteralPath (Join-Path $hostPath 'Hook.csproj')
    Invoke-ReleaseProcess dotnet @('build',(Join-Path $hostPath 'Hook.csproj'),'-c','Release','-warnaserror') $repository (Join-Path $Output 'build') | Out-Null
    $names = @('DOTNET_STARTUP_HOOKS','G5_PROBE_RESULT','G5_ARCHIVE','G5_CANDIDATE','SQLXMLANALYZER_DISABLE_COLLECTION','SQLXMLANALYZER_DISABLE_EXPERIMENTS')
    $saved = @{}; foreach ($name in $names) { $saved[$name] = [Environment]::GetEnvironmentVariable($name) }
    try {
        $env:DOTNET_STARTUP_HOOKS = Join-Path $hostPath 'bin/Release/net8.0/Hook.dll'
        $env:G5_ARCHIVE = [IO.Path]::GetFullPath($Archive)
        $env:SQLXMLANALYZER_DISABLE_COLLECTION = '1'; $env:SQLXMLANALYZER_DISABLE_EXPERIMENTS = '1'
        foreach ($item in @(@{name='candidate';path=$Candidate;isCandidate='1'},@{name='restored';path=$Restored;isCandidate='0'})) {
            $env:G5_CANDIDATE = $item.isCandidate
            # Separate child diagnostics from the script's own release.log.
            $childDirectory = Join-Path $Output $item.name
            [void][IO.Directory]::CreateDirectory($childDirectory)
            $env:G5_PROBE_RESULT = Join-Path $childDirectory 'result.json'
            Invoke-ReleaseProcess ([IO.Path]::GetFullPath($item.path)) @() $Output (Join-Path $Output $item.name) | Out-Null
            $record = Read-EvidenceJson $env:G5_PROBE_RESULT
            if ($record.Passed -isnot [bool] -or !$record.Passed -or $record.Executable -ne $item.path -or $record.ArchiveSha256 -ne $archiveHash -or
                $record.Candidate -isnot [bool] -or $record.Candidate -ne ($item.isCandidate -eq '1') -or
                $record.NewArchiveRejectedAsLegacySession -isnot [bool] -or !$record.NewArchiveRejectedAsLegacySession -or
                $record.CandidateArchiveReaderAndDisableSwitchesVerified -isnot [bool] -or $record.CandidateArchiveReaderAndDisableSwitchesVerified -ne $record.Candidate) {
                throw [IO.InvalidDataException]::new('Archive compatibility failed.')
            }
            [IO.File]::Copy($env:G5_PROBE_RESULT,(Join-Path $Output ($item.name + '.json')),$false)
        }
    } finally { foreach ($name in $names) { [Environment]::SetEnvironmentVariable($name,$saved[$name]) } }
    if ((Get-EvidenceFileHash $Candidate) -ne $candidateHash -or (Get-EvidenceFileHash $Restored) -ne $restoredHash -or (Get-EvidenceFileHash $Archive) -ne $archiveHash) {
        throw [IO.InvalidDataException]::new('Compatibility inputs changed during verification.')
    }
    $results = @('inputs.json','candidate.json','restored.json','hook/Hook.cs','hook/Hook.csproj','hook/bin/Release/net8.0/Hook.dll') + @(Get-ReleaseProcessEvidence @('candidate','restored','build'))
    Complete-AcceptanceStage $context $Output $results
},$Output)
exit $code
