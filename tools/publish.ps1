param([string]$Output = '.')
$ErrorActionPreference = 'Stop'
$projectRoot = Split-Path $PSScriptRoot -Parent
Push-Location -LiteralPath $projectRoot
try {
    $destination = if ([IO.Path]::IsPathRooted($Output)) { [IO.Path]::GetFullPath($Output) } else { [IO.Path]::GetFullPath((Join-Path $projectRoot $Output)) }
    [IO.Directory]::CreateDirectory($destination) | Out-Null
    $executable = Join-Path $destination 'AgyTools.exe'
    $staging = Join-Path $projectRoot 'publish/staging'
    if (Test-Path -LiteralPath $staging) { Remove-Item -LiteralPath $staging -Recurse -Force }
    & dotnet publish src/AgyTools.Desktop -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o $staging --nologo
    if ($LASTEXITCODE -ne 0) { throw 'Publish failed: src/AgyTools.Desktop' }
    $built = Join-Path $staging 'AgyTools.exe'
    if (-not (Test-Path -LiteralPath $built)) { throw "Single executable not produced: $built" }
    $running = Get-Process -Name 'AgyTools' -ErrorAction SilentlyContinue | Where-Object {
        try { $_.MainModule.FileName -and ([IO.Path]::GetFullPath($_.MainModule.FileName) -ieq $executable) } catch { $false }
    }
    if ($running) {
        foreach ($proc in $running) {
            Write-Output "Stopping running AgyTools.exe (PID $($proc.Id)) before replacing..."
            try { $null = $proc.CloseMainWindow() } catch {}
        }
        foreach ($proc in $running) {
            if (-not $proc.WaitForExit(3000)) {
                try { Stop-Process -Id $proc.Id -Force -ErrorAction SilentlyContinue } catch {}
                try { $null = $proc.WaitForExit(3000) } catch {}
            }
        }
        Start-Sleep -Milliseconds 300
    }
    Copy-Item -LiteralPath $built -Destination $executable -Force
    Remove-Item -LiteralPath $staging -Recurse -Force
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $fs = [System.IO.File]::OpenRead($executable)
        try { $hashHex = [BitConverter]::ToString($sha.ComputeHash($fs)).Replace('-', '') }
        finally { $fs.Dispose() }
    } finally { $sha.Dispose() }
    New-Item -ItemType Directory -Path (Join-Path $projectRoot 'artifacts') -Force | Out-Null
    [ordered]@{
        created_at = [DateTimeOffset]::Now.ToString('o')
        architecture = 'win-x64'
        self_contained = $true
        single_file = $true
        python_required = $false
        files = @([ordered]@{
            path = 'AgyTools.exe'
            sha256 = $hashHex
            bytes = (Get-Item -LiteralPath $executable).Length
        })
    } | ConvertTo-Json -Depth 5 | Set-Content -LiteralPath (Join-Path $projectRoot 'artifacts/release-manifest.json') -Encoding utf8
    Write-Output "Published single executable: $executable"
} finally {
    Pop-Location
}
