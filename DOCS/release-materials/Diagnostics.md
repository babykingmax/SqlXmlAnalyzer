# 诊断材料与故障恢复

本阶段仍使用共享异常边界与进程外 CrashHost。必须保留 GUI／CLI 各自的 `CrashHost/` 全目录，不只复制主 EXE。Debug 记录 DEBUG、WARN、ERROR、CRITICAL；Release 强制仅 ERROR、CRITICAL，启动参数不能开启低等级日志。

## 默认日志位置与排查

WPF 启动时调用 `Logger.Initialize()`，文件日志默认开启。默认目录为 `%LOCALAPPDATA%\SqlXmlAnalyzer\log`，例如当前用户的 `C:\Users\Administrator\AppData\Local\SqlXmlAnalyzer\log`。它与构建输出目录无关，因此在 `E:\SqlXmlAnalyzer\bin\Debug\net8.0-windows` 找不到 `LOG` 目录并不表示日志关闭。

使用应用中的“打开日志目录”操作，或在资源管理器地址栏输入 `%LOCALAPPDATA%\SqlXmlAnalyzer\log`。程序中的入口解析实际活动日志路径；若进程设置了 `SQLXMLANALYZER_DATA_ROOT`，默认日志位于该绝对路径的 `log` 子目录，显式自定义日志路径也会改变实际位置。隔离验收进程与日常启动进程的日志可能因此分开。

| 构建配置 | 写入等级 | 正常启动时的解释 |
| --- | --- | --- |
| Debug | DEBUG、WARN、ERROR、CRITICAL | Info／Verbose 兼容调用归并为 DEBUG；无需额外打开开关。 |
| Release | ERROR、CRITICAL | 初始化成功会创建文件，但没有错误或致命事件时可以为空；不能通过 verbose 参数开启调试日志。 |

文件名为 `SqlXmlAnalyzer_<UTC 时间>_<进程 ID>_<唯一标识>.log`。默认单文件预算 10 MiB，托管日志总量预算 100 MiB，保留期 7 天；轮转清理保留仍在使用的文件，清理属于尽力执行。

若默认目录和实际活动路径都没有日志，先确认运行的是当前构建，以及运行用户和上述环境变量。目录权限、重解析点或存储故障可能使文件日志初始化／写入失败。检查 `%TEMP%\SqlXmlAnalyzer\emergency\emergency-<进程 ID>.txt` 中的 `LOG_SINK_FAILED` 等记录，以及启动进程的标准错误输出；紧急写入也受权限与存储条件限制，不能保证所有故障都有文件。不要通过关闭安全设置解决日志路径问题。

## 异常、转储与证据

预期的校验、I/O、权限、超时和取消错误保留原失败状态，不把它们都升级成崩溃。未知异常请求 minidump；进程致命错误写 CRITICAL，由异常边界和外部监控捕获。没有成功文件时明确记录 Failed／TimedOut 等状态，不报告 Captured。

日志默认在 `%LOCALAPPDATA%/SqlXmlAnalyzer/log`；事故目录和侧车路径以错误提示、IncidentId 和 capture.json 为准。错误关联 OperationId、IncidentId、版本、模块、线程与进程。保留 `process.dmp`、`capture.json`／异常侧车及相关日志，连同本次 bundle-manifest.json 的可信 SHA-256、运行时间和复现步骤用于本地诊断。可用 Windows Debugging Tools 的 cdb/WinDbg 打开转储并核对异常代码和线程栈；验收摘要只保存哈希和校验结果，原始转储保存在私有目录。

日志、转储、采集包和实验档案都可能含敏感 SQL、标识符或参数，不能自动作为已脱敏附件公开发送。诊断导出先预览、确认再保存新文件；原始数据不能从脱敏报告反向恢复。

实验中断不自动继续执行。若记录 CleanupUncertain，先确认服务器请求结束，然后重新打开实验窗口、探测目标和确认候选。应用回退不删除事故资料，也不回滚数据库修改。旧版无法读取的新档案应完整保留给支持版本。

G5 审查修复后的最终验收记录位于运行目录的 `completed/`：校验源码、构建、子验收结果及其 SHA-256 后，才将 `pending/` 整体提交为 `completed/`。只有 `completed/verification.json` 与其 `stage-evidence.json` 一起复核通过，才是最终完成凭证；`pending/`、旧根目录的通过摘要或单个命令退出码不能代替该凭证。会话、兼容性及发布子阶段的必要记录已复制到 `completed/evidence/`，不依赖临时目录才能核对结果；原始 minidump 仍留在私有事故目录。
