param([ValidateSet('Debug','Release')][string]$Configuration = 'Debug', [switch]$TooltipsOnly, [switch]$SmallPlanOnly, [string]$OutputDirectory)
$ErrorActionPreference = 'Stop'
$repository = [IO.Path]::GetFullPath((Join-Path $PSScriptRoot '../../..'))
$probeDirectory = Join-Path ([IO.Path]::GetTempPath()) ('SqlXmlAnalyzer-PlanUi-' + [Guid]::NewGuid().ToString('N'))
if ([string]::IsNullOrWhiteSpace($OutputDirectory)) { $OutputDirectory = Join-Path $probeDirectory 'evidence' }
$outputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
New-Item -ItemType Directory -Path $probeDirectory,$outputDirectory -Force | Out-Null
Copy-Item -LiteralPath (Join-Path $repository 'Directory.Packages.props') -Destination $probeDirectory
$appProject = [Security.SecurityElement]::Escape((Join-Path $repository 'SqlXmlAnalyzer.csproj'))
$analysisProject = [Security.SecurityElement]::Escape((Join-Path $repository 'src/SqlXmlAnalyzer.Analysis/SqlXmlAnalyzer.Analysis.csproj'))
$project = @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net8.0-windows</TargetFramework><UseWPF>true</UseWPF><ImplicitUsings>enable</ImplicitUsings><Nullable>enable</Nullable></PropertyGroup>
  <ItemGroup><ProjectReference Include="$appProject" /><ProjectReference Include="$analysisProject" /></ItemGroup>
</Project>
"@
Set-Content -LiteralPath (Join-Path $probeDirectory 'Probe.csproj') -Value $project -Encoding UTF8
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'WpfProbe.cs.txt') -Destination (Join-Path $probeDirectory 'Program.cs')
dotnet build (Join-Path $probeDirectory 'Probe.csproj') -c $Configuration -m:1 -warnaserror -v minimal
if ($LASTEXITCODE -ne 0) { throw 'WPF probe build failed.' }
$probeArguments = @(('"{0}"' -f $repository), ('"{0}"' -f $outputDirectory))
if ($TooltipsOnly) { $probeArguments += '--tooltips' }
if ($SmallPlanOnly) { $probeArguments += '--small-plan' }
$probe = Start-Process -FilePath (Join-Path $probeDirectory "bin/$Configuration/net8.0-windows/Probe.exe") -ArgumentList $probeArguments -WindowStyle Hidden -PassThru -Wait -RedirectStandardOutput (Join-Path $outputDirectory 'stdout.log') -RedirectStandardError (Join-Path $outputDirectory 'stderr.log')
if ($probe.ExitCode -ne 0) { throw "WPF probe failed: $outputDirectory/stderr.log" }
Write-Output "WPF evidence: $outputDirectory"
