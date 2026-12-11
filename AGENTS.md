# Repository Guidelines

- Check `git status --short --branch` before editing and preserve existing changes and untracked files. Put temporary logs under `artifacts/`.
- Run focused `dotnet test --filter` checks for changed modules; use concise Conventional Commits (`feat:`, `fix:`, `build:`).
- Standing local delivery: after focused checks pass, close any running installed app normally, run `pwsh -NoProfile -File .\scripts\build-and-install.ps1 -UnsignedLocal`, compare SHA-256 of every file under `artifacts/publish/win-x64` against the installed target directory reported by the script, and report matched/total counts.
