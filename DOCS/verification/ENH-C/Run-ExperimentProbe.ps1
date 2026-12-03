param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [string]$Output = "$PSScriptRoot/live", [ValidateSet('15.0','17.0')][string]$EngineVersion = '17.0')
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../..").Path
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('SqlXmlAnalyzer-ExperimentProbe-' + [guid]::NewGuid().ToString('N'))
$instance = 'SxaExperiment_G4_' + [guid]::NewGuid().ToString('N')
[void][IO.Directory]::CreateDirectory($probeDirectory)
Copy-Item -LiteralPath (Join-Path $repository 'Directory.Packages.props') -Destination $probeDirectory
$reference = [System.Security.SecurityElement]::Escape((Join-Path $repository 'src/SqlXmlAnalyzer.Application/SqlXmlAnalyzer.Application.csproj'))
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><ProjectReference Include="$reference" /></ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $probeDirectory 'Probe.csproj') -Encoding utf8
Copy-Item -LiteralPath "$PSScriptRoot/ExperimentProbe.cs.txt" -Destination (Join-Path $probeDirectory 'Program.cs')
$created = $false
$outputDirectory = [IO.Path]::GetFullPath($Output)
[void][IO.Directory]::CreateDirectory($outputDirectory)
$runId = [guid]::NewGuid().ToString('N')
@{runId=$runId;startedUtc=[DateTimeOffset]::UtcNow.ToString('o');probeSha256=(Get-FileHash -LiteralPath "$PSScriptRoot/ExperimentProbe.cs.txt").Hash} | ConvertTo-Json | Set-Content -LiteralPath (Join-Path $outputDirectory 'run-started.json')
try {
    sqllocaldb create $instance $EngineVersion | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Could not create isolated LocalDB instance.' }
    $created = $true
    sqllocaldb start $instance | Out-Host
    if ($LASTEXITCODE -ne 0) { throw 'Could not start isolated LocalDB instance.' }
    dotnet run --project (Join-Path $probeDirectory 'Probe.csproj') -c $Configuration -- "(localdb)\$instance" $outputDirectory $runId
    if ($LASTEXITCODE -ne 0) { throw "Experiment acceptance failed; retained harness: $probeDirectory" }
} finally {
    if ($created -and $instance -match '^SxaExperiment_G4_[0-9a-f]{32}$') {
        sqllocaldb stop $instance -k | Out-Host
        sqllocaldb delete $instance | Out-Host
    }
}
