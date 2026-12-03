<#
.SYNOPSIS
Runs one frozen AutoQA case; each invocation creates a new RunId.
.PARAMETER SemanticOnly
Explicit UIA functions without image capture or native input. Requires Mode UiaSemantic.
Use CaseId UIA-Deadlock and UIA-Plan independently; a case failure does not authorize retries.
Without this switch the existing capture requirements and exit codes are unchanged.
#>
[CmdletBinding()]
param(
    [ValidateSet('Probe','Smoke','Regression','Matrix','ReviewOnly','UiaSemantic')][string]$Mode = 'Probe',
    [string]$AppPath,
    [string]$FrozenRoot,
    [ValidatePattern('^probe(?:-[a-zA-Z0-9]+)*$')][string]$ProbeDirectory = 'probe',
    [string]$ArtifactsRoot,
    [string]$FixtureSet,
    [string]$CaseId = 'M0-Desktop',
    [string]$EvidencePath,
    [string]$ReviewDirectory,
    [string]$ConfigurationId,
    [string]$ExpectedAppSha256,
    [ValidateRange(5,600)][int]$TimeoutSeconds = 90,
    [ValidateRange(1,60)][int]$StepTimeoutSeconds = 15,
    [switch]$AIReview,
    [switch]$SemanticOnly,
    [switch]$Build
)
$ErrorActionPreference = 'Stop'
if ($SemanticOnly -and $Mode -ne 'UiaSemantic') { throw '-SemanticOnly requires -Mode UiaSemantic.' }
if ($Build) { throw '-Build is not supported. Build and freeze the app and runner first, then pass -FrozenRoot.' }
if (-not $FrozenRoot) { throw 'All modes require -FrozenRoot with independent app and runner directories and manifests; ReviewOnly uses only the verified CrashHost helper and does not launch the application.' }
$repo = Split-Path $PSScriptRoot -Parent
if (-not $ArtifactsRoot) { $ArtifactsRoot = Join-Path $repo 'artifacts\autoqa' }
$frozenAppPath = Join-Path $FrozenRoot 'app\SqlXmlAnalyzer.exe'
if ($AppPath -and [IO.Path]::GetFullPath($AppPath) -ne [IO.Path]::GetFullPath($frozenAppPath)) {
    throw '-AppPath cannot override the application inside -FrozenRoot.'
}
$AppPath = $frozenAppPath
$runner = Join-Path (Join-Path $FrozenRoot $ProbeDirectory) 'SqlXmlAnalyzer.UiTests.exe'
if ($Mode -eq 'Matrix' -and -not $ConfigurationId) { throw 'Matrix requires -ConfigurationId, for example 1366x768-100-Light.' }
if ($ConfigurationId -and $Mode -ne 'Matrix') { throw '-ConfigurationId requires -Mode Matrix.' }
if ($ReviewDirectory -and $Mode -ne 'ReviewOnly') { throw '-ReviewDirectory requires -Mode ReviewOnly.' }
if ($Mode -eq 'UiaSemantic' -and -not $FixtureSet) { $FixtureSet = Join-Path $FrozenRoot 'domain\Fixtures\fixtures.json' }
if ($Mode -eq 'Regression') {
    if ($FixtureSet -or $CaseId -ne 'M0-Desktop' -or $ExpectedAppSha256 -or $EvidencePath) { throw 'Domain Regression uses its frozen fixture/expected manifests and complete implemented case set. Custom selections are not implemented.' }
    $domainRunner = Join-Path $FrozenRoot 'domain\SqlXmlAnalyzer.Acceptance.exe'
    if (-not (Test-Path -LiteralPath $domainRunner -PathType Leaf)) { throw 'Frozen domain runner missing. Build and freeze SqlXmlAnalyzer.Acceptance first.' }
    if ($AIReview) { Write-Warning 'Model review is not implemented. This run produces deterministic assertions and recommendations only.' }
    Write-Host 'M1 independent XML/Core/rule assertions only. Native business UI paths remain NOT_RUN.'
    & $domainRunner --app-root (Join-Path $FrozenRoot 'app') --artifacts ([IO.Path]::GetFullPath($ArtifactsRoot))
    exit $LASTEXITCODE
}
if (-not (Test-Path -LiteralPath $runner -PathType Leaf)) { throw 'Frozen runner missing. Build and freeze the runner first; check -FrozenRoot and -ProbeDirectory.' }
$arguments = @('--mode',$Mode,'--app',[IO.Path]::GetFullPath($AppPath),'--artifacts',[IO.Path]::GetFullPath($ArtifactsRoot),'--case',$CaseId,'--timeout',"$TimeoutSeconds",'--step-timeout',"$StepTimeoutSeconds")
if ($FixtureSet) { $arguments += @('--fixtures',[IO.Path]::GetFullPath($FixtureSet)) }
if ($SemanticOnly) { $arguments += '--semantic-only' }
if ($EvidencePath) { $arguments += @('--evidence',[IO.Path]::GetFullPath($EvidencePath)) }
if ($ReviewDirectory) { $arguments += @('--review-directory',[IO.Path]::GetFullPath($ReviewDirectory)) }
if ($ConfigurationId) { $arguments += @('--configuration',$ConfigurationId) }
if ($ExpectedAppSha256) { $arguments += @('--expected-app-sha256',$ExpectedAppSha256) }
if ($AIReview) { $arguments += '--ai-review'; Write-Warning 'AI review is not implemented in M0. No data will be sent; deterministic results remain authoritative.' }
if ($Mode -eq 'Probe') { Write-Host 'M0 uses the mouse/keyboard on the current Windows desktop. Keep it unlocked and avoid concurrent input.' }
& $runner @arguments
exit $LASTEXITCODE
