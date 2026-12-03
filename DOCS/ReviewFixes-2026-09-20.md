# 全仓审查缺陷修复：2026-09-20

## 行为变化

1. 目录扫描任一步枚举或子目录属性读取失败时，不返回已收集的部分文件。CLI 返回 1，输出 INPUT_COLLECTION_INCOMPLETE；取消仍为 130。成功空目录与失败扫描不再混淆。
2. REF_RULE_106_SUBQUERY_JOIN、REF_RULE_107_EXISTS_JOIN 保留 IN/EXISTS/NOT EXISTS 原 SQL。离线语法无法证明连接键唯一性、反连接非空标记、TOP/聚合及投影语义，故记录 SafetySkip，不生成错误候选。显式启用规则、dry-run 和直接 Apply 都不能绕过。
3. REF_RULE_101_ISNULL_EQUAL 保留 ISNULL/COALESCE 比较及 IN 列表。类型、长度、精度、排序规则未知时不能直接比较默认字面量。Core 的兼容 SARGable 路径使用同一保护。
4. 标量子查询转 JOIN 仍可生成候选，但为新表别名和聚合列名预留整个脚本已有标识符，按忽略大小写的集合递增分配；完整引擎与快速修复采用同一实现及规则版本。
5. 上述四个改写规则显式版本为 2.0.0，规则 ID 不变；候选仍为人工审核、等价性未证明。没有新增诊断严重度或更改 RuleConfiguration.json。

## 日志、异常与崩溃

使用现有 Logger / ExceptionPolicy / UnexpectedErrorReporter / FatalExceptionBoundary / CrashHost，不新增第二套崩溃处理器。Debug 输出 DEBUG、WARN、ERROR、CRITICAL；Release 仅 ERROR、CRITICAL。Event API 的历史 Info/Verbose 也统一归一为 DEBUG。安全跳过记录固定事件 UNSAFE_REWRITE_SKIPPED，普通日志不记录 SQL。

权限、I/O 和取消属于预期失败，不为它们滥建 DUMP。未知改写异常保留原 SQL，经统一异常报告器记录 minidump 或明确捕获失败；进入进程终止边界时升级为 CRITICAL。进程外 CrashHost 保留对 FailFast、StackOverflow 和原生异常的捕获能力。

默认日志目录为 `%LOCALAPPDATA%\SqlXmlAnalyzer\log`；DUMP 和关联事件元数据位于 `%LOCALAPPDATA%\SqlXmlAnalyzer\dumps`，必要时尝试临时目录。操作系统强制结束进程的验收要求不伪造成功转储；普通异常捕获失败也须明确报告，不能把残片当作有效 DUMP。

## 验证设计

- 保留旧测试输入，将原先期待不安全转换的断言改为原文保留、无候选、具有证据缺口说明；不跳过旧场景。
- 回归测试覆盖重复行相关的成员谓词、TOP 0/TOP WITH TIES、无 GROUP BY 聚合、NULL/OR 反连接、类型转换、字符串截断、COALESCE、IN 列表、别名大小写和引号、多个新 JOIN。
- 注入延迟枚举、子目录属性和权限/I/O 故障，验证部分扫描不能通过 CLI；取消保持取消类型。
- 使用真实 WindowsMiniDumpWriter 校验 DUMP，测试未知异常升级为致命异常时的事件关联及 Debug/Release 日志。
- 多轮提案重放测试改用受控的逐轮测试规则，继续验证第六轮选择及错误轮数拒绝行为，避免依赖已停止的不安全 EXISTS 转换。

## 最终验证结果

在本机 Windows 环境完成以下验证，新增 36 个回归测试用例；全部测试均实际执行，无跳过。

| 验证项 | Debug | Release |
| --- | --- | --- |
| `dotnet build SqlXmlAnalyzer.sln -c <配置>` | 成功，0 警告、0 错误 | 成功，0 警告、0 错误 |
| 全部 xUnit 测试 | 3,629 通过，0 失败，0 跳过 | 3,629 通过，0 失败，0 跳过 |
| 真实崩溃与调试器读取 DUMP | 5/5 通过 | 5/5 通过 |
| CLI/WPF 异常入口与助手集成 | 9/9 通过 | 9/9 通过 |

真实崩溃场景包括未处理托管异常、FailFast、StackOverflow、原生异常、子进程终止后的 FailFast。集成验证包括正常退出、未处理异常、致命 I/O/取消、CLI/WPF 致命入口、强制结束、助手缺失和错误助手。强制结束用例验证不伪造成功转储，正常退出也不生成错误转储。

另在 SQL Server 2019 与 2025 各执行 3 个标量改写案例，覆盖已有表别名、聚合投影列名和带引号的大小写冲突；原 SQL 与实际生成候选均执行成功，结果逐行一致。该结果仅验证这些案例，不把离线改写视为普遍等价证明。

- [测试统计、TRX 哈希与崩溃证据索引](verification/review-fixes-2026-09-20/verification-summary.json)
- [SQL Server 实际执行案例与结果](verification/review-fixes-2026-09-20/sql-semantic-smoke.json)
- 测试命令：`dotnet test SqlXmlAnalyzer.Tests/SqlXmlAnalyzer.Tests.csproj -c Debug --no-build`，以及同命令的 `Release` 配置。
- 进程验证脚本：`DOCS/verification/enhancement/Run-CrashAcceptance.ps1`、`Run-HostAcceptance.ps1`，均分别传入 `-Configuration Debug` 和 `-Configuration Release`。

## 依据

本次问题使用 Microsoft 官方资料和本地 SQL Server 最小案例确认，并参考 GitHub 上 EF Core 的别名管理实现。

- [Microsoft：ISNULL 的返回类型、隐式转换及截断](https://learn.microsoft.com/en-us/sql/t-sql/functions/isnull-transact-sql)
- [Microsoft：半连接、反半连接及其他 Showplan 运算符](https://learn.microsoft.com/en-us/sql/relational-databases/showplan-logical-and-physical-operators-reference)
- [Microsoft：TOP 限制返回行数](https://learn.microsoft.com/en-us/sql/t-sql/queries/top-transact-sql)
- [Microsoft：MiniDumpWriteDump 建议从独立进程捕获](https://learn.microsoft.com/en-us/windows/win32/api/minidumpapiset/nf-minidumpapiset-minidumpwritedump)
- [GitHub / EF Core：统一管理生成的 SQL 别名](https://github.com/dotnet/efcore/blob/main/src/EFCore.Relational/Query/SqlAliasManager.cs)；通过 GitHub 连接器核对，参考名称分配思路，未复制实现。
