# Codex Accountant

[简体中文](README.md) · [Published releases](https://github.com/Ayaname-Rei/codex-accountant/releases) · [MIT](LICENSE)

A Windows companion for Codex Desktop. Switch chats to see token counts, requests and estimated API cost in the title bar. Open an older conversation’s breakdown without changing the active chat. The interface is in Simplified Chinese. This is an independent community project.

![Overview with synthetic usage data](docs/images/panel-1.png)

## Install

Use Windows x64 with the packaged Codex desktop app, .NET Framework 4.8 and PowerShell 7. Optional `zstd.exe` support lets the importer read compressed history. Make sure it is available before installing.

1. Use `./Package.ps1` to generate the 0.7.0 ZIP and checksum in `dist/`, or select an available published release. The binaries are unsigned. Compare the output of `Get-FileHash .\CodexUsageMonitor-0.7.0-windows-x64.zip -Algorithm SHA256` with the checksum and review [the installer](packaging/Install.ps1).
2. Extract the ZIP. Open PowerShell 7 in the extracted directory and run `./Install.ps1 -Start`. For an existing 0.2.0, 0.3.0, 0.4.0, 0.5.0 or 0.6.0 installation, use `./Install.ps1 -CompanionOnly -Start` to keep the existing hook.
3. Review the local plugin **Codex 用量监控** in Codex’s hook settings. Reopen a named chat. Hover over the capsule to preview, click to interact and press Esc to dismiss. If two chats have the same title, rename one to resume matching.

For a synthetic preview without registering the plugin, run this from the extracted directory.

```powershell
./CodexUsageMonitor.exe --demo (Join-Path $PWD 'demo-data')
```

## Reading a bill

- **全局总览** groups requests by completion date across all projects. Open rankings and chart columns to inspect matching requests.
- **额度中心** shows multiple quota windows. Optional four-minute refresh uses Codex to query limits and account identity. Low-quota alerts are opt-in. The 5-hour and weekly cards estimate API-equivalent capacity and remaining value from local Codex costs and observed consumption. The windows overlap. Do not add their values. Estimates assume a stable model mix and a single account on this machine. They carry no cash value.
- **对话总览** shows the active conversation. **用量分析** groups usage by model, agent, reasoning effort or time. Dates default to UTC+08:00.
- **调用明细** breaks down requests and turns. Linked subagent requests are shown separately and may increase the row count.
- **历史对话** searches by title or ID and filters by project, activity and archive status. Export CSV, five-sheet XLSX, Markdown or HTML from the overview or history pages.
- **控制中心** controls the capsule, redaction, USD/CNY display, thresholds and history sync. Set independent monthly project limits, preview pricing changes across all projects and undo the last saved change. The global audit separates missing rates, incomplete usage and excluded duplicate candidates.

- **成本诊断** shows recent usage rates, estimated context occupancy, agent costs, request durations and reconciliation. Choose weekly or monthly reports on the overview. Set optional budgets, custom rates, local backups and manual external imports in Control Center.

Estimates use dated local copies of the bundled [USD price snapshot](packaging/prices.json) and optional overrides. Earlier activity uses the first available snapshot. Actual subscription charges, discounts and tool fees may differ. Account limits and official usage are separate optional queries through Codex.

## Privacy and removal

Local history import scans indexed conversations independently of the hook allowlist. The monitor keeps metering metadata in SQLite. Exports may include conversation titles and identifiers. Keep the per-user `CodexUsageMonitor/Data` directory private. To stop collection, uninstall `usage-monitor@codex-usage-monitor-local` in Codex and quit the companion. Local files remain on disk.

## Development

On Windows, run `./Build.ps1 -Test` to build the app and run the synthetic tests, or `./Package.ps1` to create a ZIP and checksum in `dist/`. See the [contribution guide](CONTRIBUTING.md) and [security notes](SECURITY.md).

Released under [MIT](LICENSE). The bundled price table is derived from Token Counter 1.11.0 and retains [Jack H’s MIT notice](packaging/PRICE-TABLE-LICENSE.txt).
