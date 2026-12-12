# 安全与隐私

## 报告问题

请优先在仓库的 [Security 页面](https://github.com/Ayaname-Rei/codex-accountant/security) 使用私密漏洞报告功能（如可用）。若入口不可用，请先开一个只请求私下联系的 Issue。公开讨论中请省略漏洞利用细节和个人数据。普通缺陷可用合成样例复现。

## 数据边界

- 程序使用 Windows 辅助功能接口识别前台 Codex 对话标题，再匹配本地索引。唯一匹配的 ID 可写入 `Data/threads.txt`，使切走后的请求仍可计入台账。
- Codex 向钩子传入事件。钩子会在内存中检查输入，包括判断用户是否发出“绑定本对话的用量监控”指令。写入台账的字段包括项目名、技术 ID、时间、模型、状态与用量等。请审阅 [UsageHook.cs](src/UsageHook.cs) 后再批准钩子。
- 历史同步独立于钩子的授权列表。它读取索引对应的本地会话文件，筛选计量记录与必要上下文。压缩文件经本机 `zstd.exe` 管道读取。台账和计量缓存不保存聊天正文、模型回复或工具输出。
- 历史同步和价格计算在本机进行。程序可通过 Codex 自带引擎发现索引位置。手动刷新额度或查询官方用量时，引擎可能联系账户服务，额度快照可写入 `Data/quota.json`。
- 默认数据目录为当前用户本地应用数据目录下的 `CodexUsageMonitor/Data`。SQLite、采集列表、设置和导出文件没有应用层加密。报表中可能含有对话标题、项目名、标识符和费用。请勿直接上传或放入公开同步目录。

## 安装与停用

从本仓库的 [Releases](https://github.com/Ayaname-Rei/codex-accountant/releases) 下载。发行包未签名，SHA-256 可用于比对文件完整性。安装前可审阅 [Install.ps1](packaging/Install.ps1) 和源码，或自行构建。只使用可信来源的 Zstandard 可执行文件。

停用钩子后，运行中的监控仍能同步历史。要停止两种采集，请在 Codex 中卸载 `usage-monitor@codex-usage-monitor-local` 并退出监控。卸载插件不会擦除本地台账或已导出的文件。
