[CmdletBinding()]
param([Parameter(Mandatory=$true)][string]$Source,[Parameter(Mandatory=$true)][string]$Destination)
$ErrorActionPreference='Stop'
function PayloadPath([string]$path) {
    $full=[IO.Path]::GetFullPath($path)
    $trimmed=$full.TrimEnd('\','/')
    if ($trimmed -eq [IO.Path]::GetPathRoot($full).TrimEnd('\','/')) { throw 'Freeze paths must not be filesystem roots.' }
    $trimmed
}
function Assert-OrdinaryPath([string]$path) {
    # Check current ancestors too: a junction can alias the source from a different textual path.
    for ($directory=[IO.DirectoryInfo]::new($path); $null -ne $directory; $directory=$directory.Parent) {
        $item=Get-Item -LiteralPath $directory.FullName -Force -ErrorAction SilentlyContinue
        if ($null -ne $item -and ($item.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'Freeze paths cannot traverse a junction or symbolic link.'
        }
    }
}
$sourceRoot=PayloadPath $Source
$destinationRoot=PayloadPath $Destination
Assert-OrdinaryPath $sourceRoot
Assert-OrdinaryPath $destinationRoot
$manifestPath=$destinationRoot+'.manifest.json'
if ((Test-Path -LiteralPath $destinationRoot) -or (Test-Path -LiteralPath $manifestPath)) {
    throw 'Freeze destination and its manifest must both be new; existing evidence is never overwritten.'
}
if ($destinationRoot.StartsWith($sourceRoot+'\',[StringComparison]::OrdinalIgnoreCase)) { throw 'Destination cannot be inside source.' }
function Inventory([string]$root) {
    # Only the explicitly supplied built payload is walked, never repository/artifacts/user roots.
    $entries=@(Get-ChildItem -LiteralPath $root -Recurse -Force)
    if (@($entries | Where-Object { $_.Attributes -band [IO.FileAttributes]::ReparsePoint }).Count) { throw 'Linked payload entries are not permitted.' }
    @($entries | Where-Object {-not $_.PSIsContainer} | Sort-Object FullName | ForEach-Object {
        [pscustomobject]@{Path=$_.FullName.Substring($root.Length+1).Replace('\','/');SHA256=(Get-FileHash -LiteralPath $_.FullName).Hash;Bytes=$_.Length}
    })
}
$before=Inventory $sourceRoot
if ($before.Count -eq 0) { throw 'Empty payload cannot be frozen.' }
New-Item -ItemType Directory -Path $destinationRoot | Out-Null
foreach($entry in $before) {
    $to=Join-Path $destinationRoot $entry.Path
    New-Item -ItemType Directory -Path (Split-Path $to) -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $sourceRoot $entry.Path) -Destination $to
}
$after=Inventory $sourceRoot
$target=Inventory $destinationRoot
$diff=@(Compare-Object $before $after -Property Path,SHA256,Bytes)+@(Compare-Object $before $target -Property Path,SHA256,Bytes)
$record=[ordered]@{Source=$sourceRoot;Destination=$destinationRoot;CreatedUtc=[DateTimeOffset]::UtcNow.ToString('o');OrdinaryCopies=$true;Stable=$diff.Count -eq 0;Files=@($target);Differences=$diff}
$json=$record | ConvertTo-Json -Depth 6
# CreateNew also protects a manifest created by another process after preflight.
$stream=[IO.File]::Open($manifestPath,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
try {
    $bytes=[Text.UTF8Encoding]::new($false).GetBytes($json+[Environment]::NewLine)
    $stream.Write($bytes,0,$bytes.Length)
} finally { $stream.Dispose() }
if($diff.Count) { throw 'Source changed during freeze or target hash differs. Retained as invalid evidence, never launch.' }
Write-Host ("Frozen {0} files: {1}" -f $target.Count,$destinationRoot)
