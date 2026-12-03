param(
    [string]$Server = 'localhost',
    [string]$Database = 'master',
    [string]$Schema = '',
    [string]$Table = '',
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [string]$Output = "$PSScriptRoot/live-result.json",
    [switch]$TrustTestCertificate
)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../..").Path
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('SqlXmlAnalyzer-CollectionProbe-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
Copy-Item -LiteralPath (Join-Path $repository 'Directory.Packages.props') -Destination $probeDirectory
$projectReference = [System.Security.SecurityElement]::Escape((Join-Path $repository 'src/SqlXmlAnalyzer.Application/SqlXmlAnalyzer.Application.csproj'))
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0</TargetFramework><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><ProjectReference Include="$projectReference" /></ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $probeDirectory 'Probe.csproj') -Encoding utf8
Copy-Item -LiteralPath "$PSScriptRoot/CollectionProbe.cs.txt" -Destination (Join-Path $probeDirectory 'Program.cs')
$probeArgs = @($Server, $Database, ([IO.Path]::GetFullPath($Output)), $Schema, $Table)
if ($TrustTestCertificate) { $probeArgs += '--trust-test-certificate' }
dotnet run --project (Join-Path $probeDirectory 'Probe.csproj') --configuration $Configuration -- @probeArgs
if ($LASTEXITCODE -ne 0) { throw "Read-only probe failed. See $Output; retained runner: $probeDirectory" }
Write-Host "Read-only evidence: $Output; retained runner: $probeDirectory"
