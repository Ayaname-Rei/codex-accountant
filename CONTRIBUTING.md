# 参与开发

界面和主要文档使用简体中文。Issues 和 Pull Requests 可用中文或英文。

## 在本机验证

使用 Windows x64、PowerShell 7 和 .NET Framework 4.8。构建脚本调用 Windows 自带的 Framework64 编译器，代码保持 C# 5 兼容。

```powershell
git clone https://github.com/Ayaname-Rei/codex-accountant.git
cd codex-accountant
./Build.ps1 -Test
```

在交互式 Windows 桌面上还可执行 `./Build.ps1 -DesktopTest`。附加测试用不抢焦点的透明 WPF 窗口验证助手段落识别和首字确认，无需真实对话。标准测试渲染 `five-560.png` 和 `five-430.png`，两者高度均为 30。

测试用合成数据生成独立索引，无需登录 Codex 或注册插件。测试文件写入 `qa-08/`，请勿把真实数据目录放在这里。

| 位置 | 职责 |
| --- | --- |
| `src/Monitor.cs`、`Views.cs`、`BillViews.cs`、`Dashboard.cs`、`QuotaPage.cs`、`Preferences.cs` | WPF 胶囊、八个面板和演示数据 |
| `src/ActiveConversationTracker.cs`、`LocalTitleIndex.cs` | 前台窗口和标题匹配 |
| `src/UsageHook.cs`、`Ledger.cs` | 事件筛选、SQLite 台账和分项计价 |
| `src/History.cs`、`HistorySync.cs` | 历史索引、计量记录、增量缓存与去重 |
| `src/Insights.cs`、`InsightViews.cs`、`PeriodReports.cs` | 诊断、预算、时间线和周期报表 |
| `src/PriceHistory.cs`、`ControlViews.cs`、`ExternalUsage.cs` | 价格快照、规则、偏好和手动导入 |
| `src/Exports.cs` | CSV、XLSX 与 HTML 导出 |
| `probe/` | 对话跟随、计价、去重、缓存、浏览和导出测试 |
| `packaging/` | 安装器、使用手册、价格快照和上游许可 |

## VS Code 扩展

使用 Node.js 20+、Python 3.9+ 和 PowerShell 7 执行 `./vscode/Package.ps1`，验证 Windows 数据来源、WSL 账户与工作区隔离、额度估算和面板渲染。测试使用合成数据。发布时只分发 dist 中的 VSIX 及校验文件，不提交本机目录或编辑器测试配置。

## 提交变更

- 请给出复现步骤、预期行为和测试结果。涉及价格时请提供公开来源、适用模型与生效范围，保留原许可。
- 改动界面后可检查 `qa-08/demo/panel-1.png` 至 `panel-8.png`，以及 `extra-9.png`（核对）和 `extra-10.png`（改价预览）。只提交经过检查的合成示例。
- 不要附上真实会话文件、数据库、配置、账户信息、导出报表或未脱敏截图。请阅读[安全与隐私](SECURITY.md)。
- 提交代码即表示同意按项目的 [MIT 许可](LICENSE) 分发该贡献。

## 本地打包

运行 `./Package.ps1` 会重新编译并测试，再按文件清单生成 `dist/` 中的 ZIP 和 SHA-256 文件。脚本不会安装应用或发布到 GitHub。自编译的文件可能因编译器生成的标识符和时间戳而与发布包的哈希不同。
