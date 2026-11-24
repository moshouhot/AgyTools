$ErrorActionPreference = "Stop"
$RepoRoot = Split-Path -Parent $PSScriptRoot
Set-Location -LiteralPath $RepoRoot

Write-Output "=== [1/4] Python bytecode syntax check ==="
$PyFiles = Get-ChildItem -LiteralPath "$RepoRoot\prototype", "$RepoRoot\tests" -Filter "*.py" -File
$PyFiles += Get-Item -LiteralPath "$RepoRoot\AgyTools.pyw"
foreach ($f in $PyFiles) {
    python -B -m py_compile $f.FullName
    if ($LASTEXITCODE -ne 0) { throw "py_compile failed on $($f.FullName)" }
}
Write-Output "Compiled $($PyFiles.Count) files cleanly."

Write-Output "=== [2/4] CLI contract check ==="
$ver = python -B .\prototype\app.py --version
if ($LASTEXITCODE -ne 0) { throw "CLI --version failed" }
Write-Output $ver
python -B .\prototype\app.py --help | Out-Null
if ($LASTEXITCODE -ne 0) { throw "CLI --help failed" }

Write-Output "=== [3/4] Unit test suite ==="
python -B -m unittest discover -s tests -v
if ($LASTEXITCODE -ne 0) { throw "Unit tests failed" }

Write-Output "=== [4/4] Tk GUI smoke regression ==="
python -B .\tests\gui_smoke.py
if ($LASTEXITCODE -ne 0) { throw "GUI smoke tests failed" }

Write-Output "ALL VERIFICATION CHECKS PASSED."
