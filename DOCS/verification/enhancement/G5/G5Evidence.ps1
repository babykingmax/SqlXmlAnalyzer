#requires -Version 7.4
. "$PSScriptRoot/../../IMP-29/AcceptanceEvidence.ps1"

function Copy-G5EvidenceFile([string]$SourceRoot, [string]$DestinationRoot, $Record) {
    if ([string]::IsNullOrWhiteSpace($Record.Path) -or [IO.Path]::IsPathRooted($Record.Path) -or
        @($Record.Path -split '[/\\]' | Where-Object { $_ -in @('','.', '..') }).Count) {
        throw [IO.InvalidDataException]::new('Evidence path must be canonical and relative.')
    }
    # Get-EvidenceHash rejects traversal before either path is used.
    $null = Get-EvidenceHash $SourceRoot $Record.Path
    $source = Join-Path $SourceRoot $Record.Path
    $destination = Join-Path $DestinationRoot $Record.Path
    $sourceStream = [IO.File]::Open($source,[IO.FileMode]::Open,[IO.FileAccess]::Read,[IO.FileShare]::Read)
    try {
        $actual = [pscustomobject]@{Path=$Record.Path;Bytes=$sourceStream.Length;Sha256=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($sourceStream))}
        Assert-EvidenceRecords @($Record) @($actual)
        $sourceStream.Position = 0
        [void][IO.Directory]::CreateDirectory([IO.Path]::GetDirectoryName($destination))
        $target = [IO.File]::Open($destination,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
        try { $sourceStream.CopyTo($target); $target.Flush($true) } finally { $target.Dispose() }
    } finally { $sourceStream.Dispose() }
    Assert-EvidenceFiles $DestinationRoot @($Record)
}

function Import-G5Stage([string]$Source, [string]$Staging, [string]$Name, [string]$BuildSha256, [string[]]$RequiredResults) {
    if ($Name -notmatch '\A[a-z0-9-]+\z') { throw [IO.InvalidDataException]::new('Invalid child evidence name.') }
    $stageRecord = Get-EvidenceHash $Source 'stage-evidence.json'
    $stage = Assert-AcceptanceStage $Source $BuildSha256 $RequiredResults
    $destination = Join-Path $Staging "evidence/$Name"
    if ([IO.Path]::Exists($destination)) { throw [IO.IOException]::new('Child evidence destination already exists.') }
    foreach ($record in @($stage.Results) + @($stageRecord)) { Copy-G5EvidenceFile $Source $destination $record }
    $null = Assert-AcceptanceStage $destination $BuildSha256 $RequiredResults
    @($stage.Results) + @($stageRecord) | ForEach-Object {
        [pscustomobject]@{Path="evidence/$Name/$($_.Path)";Bytes=$_.Bytes;Sha256=$_.Sha256}
    }
}

function Complete-G5Acceptance($Context, [string]$Output, $Verification, $Records) {
    $root = [IO.Path]::GetFullPath($Output)
    # Both resolved move targets are fixed direct children of the caller's run directory.
    $pending = [IO.Path]::GetFullPath((Join-Path $root 'pending'))
    $completed = [IO.Path]::GetFullPath((Join-Path $root 'completed'))
    foreach ($path in @($pending,$completed)) {
        if ([IO.Path]::GetDirectoryName($path) -ne $root.TrimEnd('/','\')) { throw [IO.InvalidDataException]::new('Completion path escapes run directory.') }
    }
    if ([IO.Path]::Exists($completed)) { throw [IO.IOException]::new('Completed G5 evidence must not be overwritten.') }
    if ($Verification.Gate -cne 'G5' -or $Verification.Passed -isnot [bool] -or !$Verification.Passed) {
        throw [IO.InvalidDataException]::new('Invalid G5 verification result.')
    }
    # Only completed/ is a committed result. A failed validation, write or interrupted
    # process may retain pending/ for diagnosis, but cannot expose a final pass record.
    Assert-EvidenceFiles $pending $Records
    Write-NewEvidenceJson (Join-Path $pending 'verification.json') $Verification
    $boundResults = @($Records.Path) + @('verification.json')
    Complete-AcceptanceStage $Context $pending $boundResults
    $null = Assert-AcceptanceStage $pending $Context.BuildSha256 $boundResults
    Assert-EvidenceFiles $pending $Records
    [IO.Directory]::Move($pending,$completed)
    $completed
}
