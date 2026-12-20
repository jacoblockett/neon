# Neon Agent Runbook

## Build, Test & Install

- Use the offline zero-NuGet .NET 8 build with repo `NuGet.Config`. Release builds of `src\NeMonitor\NeMonitor.csproj` must finish with 0 warnings and 0 errors, and `tests\NeMonitor.Tests\NeMonitor.Tests.csproj` must pass.
- While iterating on UI or behavior, test locally from `dist\Ne.exe` or `--screenshot-dir` captures. Do not silently reinstall over `C:\Users\jacob\AppData\Local\Programs\NeUsageMonitor\Ne.exe` until the user asks to install.
- Rebuild the installer via `scripts\build-installer.ps1` only when ready to install. Launch installed `Ne.exe --minimized` detached via WMI `Win32_Process.Create` or `explorer.exe`, never bare `Start-Process`.
- Verify live process survival in a separate command after launch and check `%LOCALAPPDATA%\NeMonitor\app.log` for clean sync output and zero errors.

## Security & Runtime Invariants

- Zero-ban-risk data boundary: read only local Antigravity transcripts under `%USERPROFILE%\.gemini\antigravity\brain\*\.system_generated\logs\transcript.jsonl` and conservatively invoke the official `agy usage --json` CLI. Never read OAuth tokens, credentials, or undocumented endpoints.
- Always spawn `agy.exe` with `CreateNoWindow = true` and `AGY_CLI_DISABLE_AUTO_UPDATE=true` so `agy --bg-updater` never triggers a visible Windows Terminal flash via DCOM.

## Product & Visual Invariants

- Display name is Neon everywhere users see it, with the periodic-table `Ne` icon badge preserved.
- Dark obsidian and neon theme only; never add a Light mode or light theme toggle.
- Keep the single-page primary Overview, progressive-disclosure Details view, inline Settings drawer, and matching dark WPF tray menu at locked consistent dimensions with zero developer debug jargon or unmeasurable metrics.
