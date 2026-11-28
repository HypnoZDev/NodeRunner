# Builds the portable, self-contained version of NodeRunner and zips it.
# Usage (from the repository root):  ./build/publish.ps1
#   -SkipTests       when the tests have just run (continuous integration)
#   -OutputRoot dir  where the folder and the ZIP go (default: publish/)
param(
    [switch]$SkipTests,
    [string]$OutputRoot = ""
)
$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
if ($OutputRoot -eq "") { $OutputRoot = Join-Path $root "publish" }
$out = Join-Path $OutputRoot "NodeRunner"

# No archive if a test fails.
if (-not $SkipTests) {
    dotnet test (Join-Path $root "tests/NodeRunner.Tests/NodeRunner.Tests.csproj") -c Release
    if ($LASTEXITCODE -ne 0) { throw "tests failed" }
}

if (Test-Path $out) { Remove-Item $out -Recurse -Force }

dotnet publish (Join-Path $root "src/NodeRunner.App/NodeRunner.App.csproj") `
    -c Release -r win-x64 --self-contained true -o $out
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

$version = (Get-Item (Join-Path $out "NodeRunner.dll")).VersionInfo.ProductVersion -replace '\+.*$', ''
$zip = Join-Path $OutputRoot "NodeRunner-$version-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $out "*") -DestinationPath $zip

Write-Host "OK : $zip"
