# G5 发布验收审查修复

**三项审查问题已修复，完整 G5 重验通过。** 最终运行 `20260920T032655Z-7b2b32c6` 退出码为 0；旧运行结果未替代新证据。另修复验收源码副本误入 WPF 编译的问题。

## 本轮结果与交付

| 项目 | 最终结果 |
| --- | --- |
| Debug／Release 严格 Rebuild | 两配置均 0 警告、0 错误 |
| Debug／Release 全量单元测试 | 各 3593 项通过，0 失败、0 跳过 |
| 本轮新增回归 | 各 17 项通过，包含未知异常真实 minidump 及日志分级检查 |
| 发布诊断 | Debug 12／12、Release 最终候选 12／12；共 20 份崩溃转储通过 cdb 栈和运行时核验 |
| 回退／会话／兼容性 | 6 条实际 CLI 命令通过；新旧发布 GUI 会话与兼容性 hook 通过；原 SQL 字节／BOM、配置和计划快照恢复，当前 SQL 保留 |
| ZIP | 47 个清单文件在独立解包后验证通过 |
| 最终完成证据 | 87 个结果直接绑定；发布、回退、会话、兼容性 4 个子阶段复核通过；`pending/` 已不存在 |
| 提交后复核 | 当前源码、两配置构建／测试记录、最终阶段及四个子阶段的完整性再次核验通过 |

- [阶段交付 ZIP](../publish/enh-g5-20260920T032655Z-7b2b32c6.zip)
- [最终通过记录](verification/enhancement/G5/runs/20260920T032655Z-7b2b32c6/completed/verification.json)／[绑定清单](verification/enhancement/G5/runs/20260920T032655Z-7b2b32c6/completed/stage-evidence.json)
- [Debug 发布诊断](verification/enhancement/G5/runs/20260920T032655Z-7b2b32c6/completed/evidence/package-debug/publish-acceptance.json)／[Release 发布诊断](verification/enhancement/G5/runs/20260920T032655Z-7b2b32c6/completed/evidence/package-release/publish-acceptance.json)
- 候选 ID：`2.0.0-enh-g5-20260920T033310Z-996dc502`
- ZIP SHA-256：`0158F1074D2239BD07A4B12B6A237C0617B4ADF016ED90E51C3499099BCBC2DA`
- 候选清单 SHA-256：`D344921C1E324D061C75F4A12009D54F5693BBC3B8D17F2AA2B5A6C9931F8276`
- 构建证据 SHA-256：`5804F86412983FFB13601F4410F4E54BE0A0C1294D4A3457A8689F326D86585D`
- 最终阶段清单 SHA-256：`C0D8C20538A848401EB4BAEC4D43E036D89DCEBF65FEFE5DB064CDC0ADE13D15`

完整构建日志、TRX 及源码／二进制哈希保留在本轮运行的 `build/`。正式验收副本位于 `completed/evidence/`；原始回退材料位于 `.tmp.g5-20260920T032655Z-7b2b32c6`，原始转储路径在发布诊断摘要中。日志仍为 Debug：DEBUG／WARN／ERROR／CRITICAL；Release：ERROR／CRITICAL。包内 `ApprovedForDistribution=false` 保持不变。

## 修复与加固

1. 最终结果改为目录提交：`pending/` 保存工作材料，完整源码／二进制／测试记录及结果哈希复核成功后，才同卷、不覆盖地移动为 `completed/`。最终校验、文件写入失败或进程中断时，不存在最终完成目录；已有完成记录不可覆盖。只承诺本地文件系统正常操作下的提交边界，不宣称断电或介质损坏恢复保证。
2. 发布、回退、会话及兼容性子阶段逐一验证同次构建身份和必需记录，随后复制并复验必要文件和阶段清单；复制持有只读共享句柄，拒绝非规范相对路径和覆盖。最终阶段直接绑定全部副本的长度与 SHA-256。原临时记录清理后副本仍可核验；副本被修改／删除时核验拒绝。Debug／Release 发布诊断摘要也复制并绑定，不依赖手工补充索引。
3. 兼容性脚本和真实启动 hook 都接入共享 `ReleaseOperation`。反射包装异常由边界解包，未知异常保留真实 minidump 和错误日志，预期 I/O／取消保持失败／取消状态；在日志刷新、关闭后退出。核心诊断组件无法加载时明确报告不可用，不声称已生成转储。兼容性记录额外核对布尔类型、实际 EXE、档案哈希、候选身份及输入前后不变。

新增 17 项回归：12 项脚本进程测试覆盖成功、源码／构建变化、证据修改／缺失、提交写入失败、已有完成结果、子阶段构建不匹配、原临时证据删除后副本可用、提交后篡改；3 项直接编译真实 hook 源码的测试覆盖反射包装的未知异常／I/O／取消，并检查实际转储及双配置日志策略；2 项实际 MSBuild 项目求值测试在 pending／completed 下放置带编译错误的源码，确认它们不会进入产品编译清单。

首轮 `20260920T031651Z-7a8fd3d2` 完成双配置 3591 项全量测试、候选发布和回退／兼容性，但 Debug 发布构建发现根 WPF 项目的默认 glob 纳入了保留的 hook 源码。已将 G5 运行材料整体排除于产品默认项目项，并补上述 2 项回归。该失败运行保留，未生成 `completed/`，不登记通过；最终结果使用修复后的独立完整运行。

## 检索依据

本轮问题属于 .NET／PowerShell 发布基础设施，优先采用 Microsoft 官方文档，并通过 GitHub 连接器查阅 Microsoft 的公开实现；未用不相关的 SQL Server 社区案例代替运行时规范。

- `Directory.Move` 在目标已存在或跨卷时拒绝移动，用于本轮同父目录、不覆盖提交。[Microsoft 文档](https://learn.microsoft.com/en-us/dotnet/api/system.io.directory.move?view=net-10.0)
- `FileStream.Flush(true)` 刷新中间缓冲；本轮对新建证据副本使用该调用。[Microsoft 文档](https://learn.microsoft.com/en-us/dotnet/api/system.io.filestream.flush?view=net-10.0)
- `TargetInvocationException.InnerException` 保留被调用方法抛出的异常；退出进程之前应完成清理，因为 `Environment.Exit` 不执行尚未运行的 finally。[异常文档](https://learn.microsoft.com/en-us/dotnet/api/system.reflection.targetinvocationexception.-ctor?view=net-10.0)／[退出文档](https://learn.microsoft.com/en-us/dotnet/api/system.environment.exit?view=net-10.0)
- 哈希用于校验内容变化，默认 SHA-256；本轮明确使用 SHA-256，不把哈希等同于签名。[PowerShell 文档](https://learn.microsoft.com/en-us/powershell/module/microsoft.powershell.utility/get-filehash?view=powershell-7.5)
- .NET Runtime 的 ZIP 提取实现先完成临时输出再移动到目标，体现失败时避免公开未完成结果的处理方式。本轮借鉴提交顺序，未复制其覆盖目标策略。[固定提交源码](https://github.com/dotnet/runtime/blob/7888feef8b35f9db4fec0868eea1f8a158e3ba3e/src/libraries/System.IO.Compression.ZipFile/src/System/IO/Compression/ZipFileExtensions.ZipArchiveEntry.Extract.cs)

## 验收边界

沿用 Windows x64 本地 A／B／C 阶段包范围，未签名、未公开分发。Startup hook 验证真实发布程序集行为，不冒充人工 UI、物理网络或生产 SQL Server 环境验收；回退不撤销数据库修改。
