# AgyTools Repository Rules

## Versioning Policy
- **Default to bumping the version on every code modification**: Whenever making functional changes, bug fixes, or UI updates to `AgyTools`, automatically increment the patch version (e.g. `1.2.8` -> `1.2.9`, unless a minor/major bump is requested) before verifying and building `AgyTools.exe` — do not wait to be asked separately.
- Keep version numbers synchronized across:
  1. `Directory.Build.props` (`<Version>`)
  2. `src/AgyTools.Core/Models/CoreModels.cs` (`AppConstants.Version`)
  3. `README.md` (title heading)
  4. `docs/进度.md` (header current version + changelog section)

## Verification & Packaging
- Always run `powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-csharp.ps1` after code or version changes (must pass with 0 warnings, 0 errors, all smoke tests, CLI contract, and WPF ShellSmoke).
- Build the root self-contained single-file executable via `powershell -NoProfile -ExecutionPolicy Bypass -File tools\publish.ps1` (which also updates `artifacts/release-manifest.json`).
