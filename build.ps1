# Runs the tests and publishes a single-file AppSweep.exe to .\dist (needs the .NET 8 SDK).
param([switch]$SkipTests)
$ErrorActionPreference = 'Stop'
if (-not $SkipTests) {
    dotnet test "$PSScriptRoot\tests\AppSweep.Tests" --nologo
    if ($LASTEXITCODE) { throw 'Tests failed' }
}
dotnet publish "$PSScriptRoot\src\AppSweep" -c Release -p:PublishSingleFile=true -o "$PSScriptRoot\dist" --nologo
if ($LASTEXITCODE) { throw 'Publish failed' }
Write-Host "Ready: $PSScriptRoot\dist\AppSweep.exe"
