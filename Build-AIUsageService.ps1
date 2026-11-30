param([string]$Runtime = 'win-x64')
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Host\AIUsageService.csproj'
$output = Join-Path $PSScriptRoot "bin\$Runtime"
dotnet publish $project -c Release -r $Runtime --self-contained true -o $output
if ($LASTEXITCODE -ne 0) { throw 'AI Usage Service publish failed.' }
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'Install-AIUsageService.ps1') -Destination $output
Copy-Item -LiteralPath (Join-Path $PSScriptRoot 'README.md') -Destination $output
$archive = Join-Path (Split-Path $output) "AIUsageService-$Runtime.zip"
Compress-Archive -Path (Join-Path $output '*') -DestinationPath $archive -Force
Write-Output $archive
