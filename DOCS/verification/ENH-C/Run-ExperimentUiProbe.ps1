param([string]$Output = "$PSScriptRoot/ui", [ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [Parameter(Mandatory)][string]$Archive)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../..").Path
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('SqlXmlAnalyzer-ExperimentUi-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $probeDirectory | Out-Null
Copy-Item -LiteralPath (Join-Path $repository 'Directory.Packages.props') -Destination $probeDirectory
$projectReference = [System.Security.SecurityElement]::Escape((Join-Path $repository 'SqlXmlAnalyzer.csproj'))
@"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0-windows</TargetFramework><UseWPF>true</UseWPF><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><ProjectReference Include="$projectReference" /></ItemGroup>
  <ItemGroup><RuntimeHostConfigurationOption Include="Switch.System.Windows.Media.ShouldRenderEvenWhenNoDisplayDevicesAreAvailable" Value="true" /></ItemGroup>
</Project>
"@ | Set-Content -LiteralPath (Join-Path $probeDirectory 'Probe.csproj') -Encoding utf8
Copy-Item -LiteralPath "$PSScriptRoot/ExperimentUiProbe.cs.txt" -Destination (Join-Path $probeDirectory 'Program.cs')
dotnet run --project (Join-Path $probeDirectory 'Probe.csproj') --configuration $Configuration -- ([IO.Path]::GetFullPath($Output)) (Join-Path $repository 'App.xaml') ([IO.Path]::GetFullPath($Archive))
if ($LASTEXITCODE -ne 0) { throw "UI rendering failed; retained runner: $probeDirectory" }

