param(
    [switch]$Desktop,
    [switch]$StartMenu
)

$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
$Launcher = Join-Path $RepoRoot "AgyTools.pyw"
if (-not (Test-Path -LiteralPath $Launcher)) {
    throw "Missing launcher: $Launcher"
}

$Pythonw = (Get-Command pythonw.exe -ErrorAction SilentlyContinue).Source
if (-not $Pythonw) {
    $Python = (Get-Command python.exe -ErrorAction Stop).Source
    $Candidate = Join-Path (Split-Path -Parent $Python) "pythonw.exe"
    if (Test-Path -LiteralPath $Candidate) { $Pythonw = $Candidate } else { $Pythonw = $Python }
}

if (-not $Desktop -and -not $StartMenu) {
    $Desktop = $true
}

$Shell = New-Object -ComObject WScript.Shell
$Targets = @()
if ($Desktop) {
    $Targets += Join-Path ([Environment]::GetFolderPath("Desktop")) "AGY 工具箱.lnk"
}
if ($StartMenu) {
    $Programs = [Environment]::GetFolderPath("Programs")
    $Targets += Join-Path $Programs "AGY 工具箱.lnk"
}

foreach ($LinkPath in $Targets) {
    $Shortcut = $Shell.CreateShortcut($LinkPath)
    $Shortcut.TargetPath = $Pythonw
    $Shortcut.Arguments = "-B `"$Launcher`""
    $Shortcut.WorkingDirectory = $RepoRoot
    $Shortcut.Description = "AGY 工具箱 (Antigravity CLI)"
    $Shortcut.Save()
    Write-Output "Created shortcut: $LinkPath"
}
