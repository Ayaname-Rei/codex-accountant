# Codex Accountant · Codex 用量监控

[English](README.en.md) · [下载 Windows x64 版](https://github.com/Ayaname-Rei/codex-accountant/releases/download/v0.4.0/CodexUsageMonitor-0.4.0-windows-x64.zip) · [SHA-256 校验文件](https://github.com/Ayaname-Rei/codex-accountant/releases/download/v0.4.0/CodexUsageMonitor-0.4.0-windows-x64.zip.sha256) · [版本记录](CHANGELOG.md) · [MIT 许可](LICENSE)

切换 Codex 对话时，标题栏上的小胶囊会显示这条对话的 Token、API 估值和请求次数。想知道哪一轮最贵，可以点开胶囊逐次查看，也可以翻阅其他对话的历史账单。

![标题栏胶囊显示 58,000 Token、约 0.1184 美元和 3 次请求](docs/images/capsule.png)

![对话总览，展示一次对话的费用、趋势、缓存节省和最近一次请求](docs/images/panel-1.png)

截图使用程序自带的合成数据。项目由社区独立维护，界面为简体中文。**API 估值按随包价格表计算，实际订阅扣费请以账户账单为准。**

## 快速开始

准备 Windows x64、Windows 应用包版 Codex 桌面客户端、.NET Framework 4.8 和 PowerShell 7。若要导入压缩历史，请先安装可信来源的 Zstandard，确保 PowerShell 能找到 `zstd.exe`。

1. 从 [Releases](https://github.com/Ayaname-Rei/codex-accountant/releases/latest) 下载 `CodexUsageMonitor-0.4.0-windows-x64.zip` 和同名的 `.sha256`。带有 “Source code” 的压缩包供开发者编译。
2. 发行包未签名。用下方命令计算 ZIP 的 SHA-256，与校验文件比对，解压后审阅[安装脚本](packaging/Install.ps1)。

   ```powershell
   Get-FileHash .\CodexUsageMonitor-0.4.0-windows-x64.zip -Algorithm SHA256
   ```

3. 在解压目录打开 PowerShell 7。首次安装运行下方命令。已有 0.2.0 或 0.3.0 的用户请使用 `./Install.ps1 -CompanionOnly -Start` 保留原钩子。

   ```powershell
   ./Install.ps1 -Start
   ```

4. 安装器会在当前用户目录写入程序、生成开始菜单快捷方式并向 Codex 注册本地插件。在 Codex 的 Hooks 设置中审核 **Codex 用量监控**，再打开一条有标题的本地对话。首次历史同步可能需要一些时间。

想先体验界面，可以在解压目录运行演示模式。它使用单独的示例目录，无需注册插件。

```powershell
./CodexUsageMonitor.exe --demo (Join-Path $PWD 'demo-data')
```

## 查看一条对话的费用

悬停胶囊可预览，点击后可以操作面板。按 Esc 或点击面板外部收起。

| 页面 | 可以查看的内容 |
| --- | --- |
| 对话总览 | 主对话累计用量、最近 24 次请求趋势、缓存节省估值与官方用量查询 |
| 用量分析 | 按日期、模型、代理或推理强度拆分用量和费用 |
| 调用明细 | 按轮次展开，核对单次请求的未缓存输入、缓存读取、写入和输出费用 |
| 历史对话 | 按标题或 ID 搜索，按项目、时间、归档状态筛选，按费用排序 |
| 控制中心 | 开关金额、请求次数和悬停预览，检查导入进度与价格快照 |

![历史对话列表，展示两条示例对话的金额和计价覆盖情况](docs/images/panel-4.png)

浏览旧账单时，胶囊仍跟随前台对话。点击「返回当前对话」或收起面板即可返回。总览页导出当前对话的调用明细，历史页导出筛选后的对话汇总，支持 CSV、XLSX 和 HTML。

<details>
<summary>展开查看用量分析、调用明细和控制中心</summary>

![按模型与时间分析费用](docs/images/panel-2.png)
![逐请求查看输入、缓存和输出的分项费用](docs/images/panel-3.png)
![设置胶囊并检查同步状态](docs/images/panel-5.png)

</details>

## 如何理解金额

程序按请求合并本地历史和实时钩子记录，优先用响应 ID 去重。输入先扣除缓存读取和写入，再分别乘以[价格表](packaging/prices.json)中的单价。推理 Token 已计入输出。历史会按随包快照重算，工具费、折扣和地区差异等可能影响实际金额。时间按 UTC+08:00 显示。

例如，截图中的最近一次请求有 12,000 个输入 Token，其中 4,000 个命中缓存，另有 1,000 个输出 Token。按示例模型的标准档，三项费用分别是 0.0160、0.0008 和 0.0100 美元，合计 **0.0268 美元**。

- **完整** 表示已计价 Token 与索引总量一致。**部分** 表示仍有未覆盖用量。**待核对** 表示去重后的明细用量超过索引。
- 缺少单价或用量拆分时，该请求不会按零元处理。只有索引总量时，可能暂时没有金额。
- 总览单列关联子代理费用。调用明细默认包含子代理，因此行数可能多于总览中的主对话请求数。
- 「查询官方用量」和「刷新额度」借助 Codex 自带引擎获取数据，账户可能不返回单条对话的金额。

## 隐私与故障排查

历史同步在本机处理索引对应的会话文件，范围独立于钩子授权列表。台账和计量缓存不保存聊天正文。导出文件可能包含对话标题、项目名和技术 ID，请妥善保管。详见[安全与隐私](SECURITY.md)。

| 现象 | 建议 |
| --- | --- |
| 看不到胶囊 | 将 Codex 切到前台并打开有标题的对话。窗口过窄时从托盘打开，或从开始菜单启动监控。 |
| 提示同名对话 | 给其中一条改名，等待索引更新。无法唯一匹配时胶囊会清空数字。 |
| 历史记录少或暂时没有估值 | 在控制中心查看同步状态，确认索引目录和 Zstandard 可用，再点「同步历史」。 |
| 停用钩子后仍有历史更新 | 卸载本地插件 `usage-monitor@codex-usage-monitor-local` 并退出监控。已有数据保留在用户本地应用数据目录的 `CodexUsageMonitor/Data`。 |

安装参数、历史导入范围与计价规则见[使用手册](packaging/README.md)。桌面版的窗口结构、索引格式和钩子接口变化可能影响兼容性。

## 从源码构建

```powershell
git clone https://github.com/Ayaname-Rei/codex-accountant.git
cd codex-accountant
./Build.ps1 -Test
```

构建产物位于 `build-0.4.0/`。运行 `./Package.ps1` 可生成 ZIP 和校验文件。欢迎阅读[贡献指南](CONTRIBUTING.md)或提交[问题反馈](https://github.com/Ayaname-Rei/codex-accountant/issues)。

本项目使用 [MIT 许可](LICENSE)。价格表基于 Token Counter 1.11.0，保留 [Jack H 的原始 MIT 许可](packaging/PRICE-TABLE-LICENSE.txt)。
