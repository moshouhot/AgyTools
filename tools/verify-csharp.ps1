param([string]$Configuration = 'Release')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $projectRoot
try {
    New-Item -ItemType Directory -Path artifacts/csharp -Force | Out-Null
    Write-Output "=== [1/4] Build AgyTools.slnx ($Configuration, warnings=errors) ==="
    & dotnet build AgyTools.slnx -c $Configuration --nologo
    if ($LASTEXITCODE -ne 0) { throw 'C# build failed.' }

    Write-Output "=== [2/4] Run AgyTools.SmokeTests ==="
    & dotnet run --project tests/AgyTools.SmokeTests -c $Configuration --no-build
    if ($LASTEXITCODE -ne 0) { throw 'AgyTools.SmokeTests failed.' }

    Write-Output "=== [3/4] Verify Desktop CLI contract ==="
    $exe = Join-Path $projectRoot "src/AgyTools.Desktop/bin/$Configuration/net10.0-windows/AgyTools.exe"
    $ver = (& $exe --version | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or $ver -notmatch '^AgyTools \d+\.\d+\.\d+') { throw "AgyTools.exe --version failed: '$ver'" }
    Write-Output $ver
    & $exe --help | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'AgyTools.exe --help failed.' }
    $dupA = Join-Path $projectRoot 'artifacts/csharp/dup-a'
    $dupB = Join-Path $projectRoot 'artifacts/csharp/dup-b'
    $dupProc = Start-Process -FilePath $exe -ArgumentList @('--state-dir', "`"$dupA`"", '--state-dir', "`"$dupB`"", '--tray') -NoNewWindow -PassThru -Wait
    if ($dupProc.ExitCode -ne 2) { throw "AgyTools.exe duplicate --state-dir --tray expected exit 2, got $($dupProc.ExitCode)" }

    Write-Output "=== [4/4] Run WPF ShellSmoke (100% & 150% DPI, 0 binding errors) ==="
    $smokeDir = Join-Path $projectRoot ("artifacts/csharp/shell-" + [guid]::NewGuid().ToString('N').Substring(0, 8))
    $proc = Start-Process -FilePath $exe -ArgumentList @('--smoke', '--output', "`"$smokeDir`"") -WindowStyle Hidden -PassThru -Wait
    $summaryPath = Join-Path $smokeDir 'summary.json'
    if ($proc.ExitCode -ne 0 -or -not (Test-Path -LiteralPath $summaryPath)) {
        throw "ShellSmoke failed; inspect $smokeDir"
    }
    $summary = Get-Content -LiteralPath $summaryPath -Raw | ConvertFrom-Json
    if (-not $summary.passed -or $summary.binding_errors -ne 0 -or $summary.network_calls -ne 0) {
        throw "ShellSmoke summary invalid: $summaryPath"
    }
    Copy-Item -LiteralPath $summaryPath -Destination (Join-Path $projectRoot 'artifacts/csharp/shell-summary.json') -Force
    Write-Output "C# OFFLINE VERIFICATION PASSED. Renders saved to: $smokeDir"
} finally {
    Pop-Location
}
