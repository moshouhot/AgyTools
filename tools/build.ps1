param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $projectRoot
try {
    & dotnet build AgyTools.slnx -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw 'C# build failed.' }
} finally {
    Pop-Location
}
