#requires -Version 7.0
[CmdletBinding()]
param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug')
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'ReliabilityEvidence.ps1')
$run = [DateTimeOffset]::UtcNow.ToString('yyyyMMddTHHmmssfffZ') + '-' + $Configuration
$output = Join-Path $PSScriptRoot "G1/$run"
[void][IO.Directory]::CreateDirectory($output)
Write-ReliabilityStarted $output 'evidence'
$binding = Get-ReliabilityBinding $Configuration
$results = @()
foreach ($mode in @('valid','missing','source-mismatch','binary-mismatch')) {
    $candidate = $binding | ConvertTo-Json -Depth 10 | ConvertFrom-Json
    switch ($mode) {
        'missing' { $candidate = $null }
        'source-mismatch' { $candidate.sourceSha256 = 'tampered' }
        'binary-mismatch' { $candidate.binaries[0].sha256 = 'tampered' }
    }
    $accepted = $true
    try { Assert-ReliabilityBinding $candidate $Configuration } catch { $accepted = $false }
    $passed = $accepted -eq ($mode -eq 'valid')
    $results += @{mode=$mode;status=$(if($passed){'Passed'}else{'Failed'})}
}
foreach ($mode in @('current-test-run','stale-trx','wrong-test-run')) {
    $ownedRoot = Join-Path $reliabilityRoot ('.tmp.enh-evidence-' + [guid]::NewGuid().ToString('N'))
    $identity = '20260919T000000000Z-' + [guid]::NewGuid().ToString('N')
    $directory = Join-Path $ownedRoot $identity
    [void][IO.Directory]::CreateDirectory($directory)
    @{runId=$identity} | ConvertTo-Json | Set-Content (Join-Path $ownedRoot 'test-started.json')
    # A stale fixed-name result must never satisfy a newer started run.
    [IO.File]::WriteAllText((Join-Path $ownedRoot ($Configuration.ToLowerInvariant()+'.trx')), '<old-run/>')
    if ($mode -ne 'stale-trx') {
        [IO.File]::WriteAllText((Join-Path $directory ($Configuration.ToLowerInvariant()+'.trx')), '<current-run/>')
        @{runId=$(if($mode -eq 'wrong-test-run'){'different-run'}else{$identity})} | ConvertTo-Json |
            Set-Content (Join-Path $directory 'test-evidence.json')
    }
    $accepted = $true
    try { $null = Resolve-ReliabilityTestRun $ownedRoot $Configuration } catch { $accepted = $false }
    $results += @{mode=$mode;status=$(if($accepted -eq ($mode -eq 'current-test-run')){'Passed'}else{'Failed'})}
}
Assert-ReliabilityBinding $binding $Configuration
@{schemaVersion=2;binding=$binding;cases=$results} | ConvertTo-Json -Depth 10 | Set-Content (Join-Path $output 'evidence-acceptance.json') -Encoding utf8
if(@($results | Where-Object status -ne 'Passed').Count){throw 'Evidence validation regression failed.'}
Write-Host "$Configuration evidence binding: 7/7"
