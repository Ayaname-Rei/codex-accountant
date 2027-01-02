# Codex Accountant

[简体中文](README.md) · [Published releases](https://github.com/Ayaname-Rei/codex-accountant/releases) · [MIT](LICENSE)

A Windows companion for Codex Desktop. Switch chats to see token counts, requests and estimated API cost in the title bar. Open an older conversation’s breakdown without changing the active chat. The interface is in Simplified Chinese. This is an independent community project.

![Overview with synthetic usage data](docs/images/panel-1.png)

[v0.8.0.2](https://github.com/Ayaname-Rei/codex-accountant/releases/tag/v0.8.0.2) is the second revision of 0.8.0. The ZIP retains the 0.8.0 filename and contains monitor executable version 0.8.0.2.

## VS Code preview

[Download the VS Code extension](https://github.com/Ayaname-Rei/codex-accountant/releases?q=vscode-v) or build the [Windows x64 extension](vscode/README.md) from source with PowerShell 7, Node.js 20+ and Python 3.9+ using `./vscode/Package.ps1`. Reload VS Code after upgrading.

**Version 0.4.14** fixes missing cost estimates when you resume a conversation on Windows or Remote - WSL after switching to an account with only a weekly quota. WSL also distinguishes a child session's creator from copied parent records. Reload the window and select Refresh to recalculate the current week. The panel labels costs inferred from resumed conversations.

Since version 0.4.12, usage totals for today, 7 days and 30 days include all logins. Windows counts local VS Code requests. Remote - WSL counts all Codex usage in the selected distribution's data directory. Each source has its own daily ledger. Signing out hides subscription quotas and leaves local usage visible.

The extension reads archived records when the runtime supports Zstandard. Across all workspaces, the 7-day and 30-day summaries can recover a missing day's usage from the same source's daily ledger. The panel labels recovered totals and adjusts the token chart to the selected date range. The 5-hour and weekly quota cards continue to show the current account windows.

Windows uses the official Codex extension to locate the data directory. Remote - WSL windows use Python 3 within the distribution. Both modes verify the account for quota estimates and pause in restricted windows. Set `codexAccountant.quotaRefreshSeconds` to `0` to switch from two-minute quota checks to manual checks.

## Response performance in 0.8.0

The capsule stays 30 DIP high. Four existing positions remain configurable. A single fifth field shows output tokens per elapsed request second after completion and, when available, approximate time to the first visible assistant text. The latter includes rendering and sampling delay. Foreground observation uses Windows UI Automation to check whether an assistant text fragment grows. Only a request digest and latency are stored. Visibility and observation can be switched off separately in 控制中心. Unsupported or ambiguous requests show a dash. No instantaneous token rate is inferred from characters.

## Install

Use Windows x64 with the packaged Codex desktop app, .NET Framework 4.8 and PowerShell 7. Optional `zstd.exe` support lets the importer read compressed history. Make sure it is available before installing.

1. Use `./Package.ps1` to generate the 0.8.0 ZIP and checksum in `dist/`, or select an available published release. The binaries are unsigned. Compare the output of `Get-FileHash .\CodexUsageMonitor-0.8.0-windows-x64.zip -Algorithm SHA256` with the checksum and review [the installer](packaging/Install.ps1).
2. Extract the ZIP. Open PowerShell 7 in the extracted directory and run `./Install.ps1 -Start`. For an existing 0.2.0, 0.3.0, 0.4.0, 0.5.0, 0.6.0, 0.7.0 or earlier 0.8.0 installation, use `./Install.ps1 -CompanionOnly -Start` to keep the existing hook.
3. Review the local plugin **Codex 用量监控** in Codex’s hook settings. Reopen a named chat. Hover over the capsule to preview, click to interact and press Esc to dismiss. If two chats have the same title, rename one to resume matching.

For a synthetic preview without registering the plugin, run this from the extracted directory.

```powershell
./CodexUsageMonitor.exe --demo (Join-Path $PWD 'demo-data')
```

## Reading a bill

- **全局总览** groups requests by completion date across all projects. Open rankings and chart columns to inspect matching requests.
- **额度中心** shows multiple quota windows. Optional four-minute refresh uses Codex to query limits and account identity. Low-quota alerts are opt-in. The 5-hour and weekly cards estimate API-equivalent capacity and remaining value from local Codex costs and observed consumption. One fresh snapshot with positive usage and priced requests is enough. Estimates update with each refresh and price correction. When a live refresh lacks account identity, the cards label estimates as local only, assume a single account, and pause exhaustion forecasts. Partial coverage may understate capacity. At zero usage after a normal reset, a recent same-account estimate may appear as a previous-window reference. The windows overlap. Do not add their values. Estimates assume a stable model mix and a single account on this machine. They carry no cash value.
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
