# 三项审查缺陷修复与验证（2026-09-20）

本次针对已确认的三个 P2 修复，不延伸到 UX-04～UX-06、解析算法、诊断规则、SQL 执行权限、公共报告格式或 UI 布局。复用现有 Logger、ExceptionPolicy、AnalysisSessionCoordinator 和 CrashHost。修复阶段没有新增依赖、暂存、提交或推送；后续发布整理另行记录，不改写本节的历史范围。

## 可恢复基线

- 工作区：`E:\SqlXmlAnalyzer`；分支 `codex/imp-0-19-enhancements`；HEAD `b33cf580f269e080f00a3e154cfef5b62f7cefb4`。
- 以本轮开工时文件内容为基线，不使用 HEAD 覆盖已有工作。开工时 102 个 tracked 改动、1105 个未跟踪文件；这些计数仅描述状态，不作为范围证明。
- 本地私有基线：`C:\Users\Administrator\AppData\Local\Codex\SqlXmlAnalyzer\baselines\review-three-fixes-20260920T161113-d05239ad`。
- `workspace.json` 保存分支、HEAD、索引树、状态、tracked／untracked 清单；`staged.patch` 与 `unstaged.patch` 分别保留已有差异。`files.json` 和 `files/` 保存本次文件的开工原文及 SHA-256，新文件明确记为不存在。
- `validation/` 保存实际命令、构建输出、TRX、受测源码哈希及崩溃验证日志；`after-files.json` 记录交付版本哈希。

## 修复内容与代码范围

| 问题 | 修复 | 文件 |
| --- | --- | --- |
| 旧计划解析完成后覆盖新请求 | 在第一次 await 前登记分析会话；解析结束后复核请求与取消状态。采集和实验入口共用这条生产路径。迟到异常保留旧 OperationId，通过共享诊断记录，但不覆盖新会话状态。A/B 按槽位分别判定最新请求，且检查槽位是否被其他入口修改。 | `MainWindow.DatabaseEvidence.cs`、`MainWindow.Experiments.cs`、`Services/ExternalPlanOpenService.cs` |
| 实验完成后才发现累计证据不能归档 | 执行器与归档使用同一个 8×1024×1024 字符预算，累计原始消息及实际计划。超限时保留此前完整证据，当前样本不保留其原始消息／XML，明确记录预算状态与缺失说明，后续样本保持 NotRun，仍执行服务器清理确认。如果当前样本已经失败、超时或取消，保留原状态与错误码，预算另记说明。未截断 XML，未放宽归档验证。 | `PerformanceExperimentRunner.cs`、`ExperimentArchive.cs` |
| 档案操作取消无效 | 导入、保存、分享摘要保存、前后索引证据导入均分配本次 CTS 并传递到实际 I/O；导入结果在更新 ViewModel 前再次检查取消。忙碌状态在 finally 清理，取消保留原有报告、选择及索引证据。已完成原子发布的文件仍报告保存成功，不因随后到达的取消改报失败。 | `ViewModels/ExperimentViewModel.cs`、`ExperimentArchive.cs` |

后三个新增测试文件：`SqlXmlAnalyzer.Tests/ExternalPlanOpenServiceTests.cs`、`SqlXmlAnalyzer.Tests/Experiments/ExperimentHardeningTests.cs`、`SqlXmlAnalyzer.Tests/Experiments/ExperimentFileOperationTests.cs`。加上本文，共 10 个本轮文件。没有改动原有测试断言。

取消采用 .NET 的协作式语义；正在执行的同步 XML／JSON 段和操作系统文件打开调用不能被任意强行中止，退出该段后会检查取消。不会为了让窗口立即关闭而让后台保存失去所有权，或将仍可能发布文件的任务误报为已取消。

## 回归测试设计

| 验收项 | 自动化证据 |
| --- | --- |
| 旧解析晚于新解析、文件打开或取消；旧异常不能覆盖新状态 | `ExternalPlanOpenServiceTests`：可控制完成次序的 TaskCompletionSource，包含不遵守取消的解析器；检查实际生产协调服务的请求身份、发布结果和日志 OperationId。 |
| A/B 独立槽位、其他入口已改变槽位、迟到错误 | 同一测试类：按槽位的最新请求及发布前身份条件；不创建分析会话。 |
| 累计预算低于、等于及超过边界 | `ExperimentHardeningTests`：8 组参数、16 份明确标为合成的 XML；单份分别为 500000、524288、600098 字符。最后一例独立预期保留 13 份计划，第 142 个调用记录超限，最后两个样本 NotRun。 |
| 部分结果确实可以保存、导入、生成分享摘要 | 上述测试真实调用 `ExperimentArchive.SaveAsync`、`LoadAsync`、`CreateSharePreview` 和摘要保存，核对完整报告及 XML 原文；不是只测试大小辅助函数。 |
| 消息也占用预算、清理不确定仍阻止后续实验 | 同一测试类：128×65536 字符消息耗尽预算；清理不确定继续锁住 runner，归档仍能验证。 |
| 预算问题不能掩盖原始故障 | 同一测试类：失败、超时、取消分别与超预算叠加，检查原状态及原错误码保留、预算单独说明、后续未执行与清理确认。 |
| 导入／索引证据取消、迟到读取、忙碌期间重入及再次操作 | `ExperimentFileOperationTests`：通过生产 ViewModel 的内部 I/O 注入点控制返回次序，检查令牌、原报告／选择、索引证据及忙碌状态。 |
| 保存及分享取消；原子提交后到达取消 | 同一测试类：实际归档发布路径，检查文件是否存在、是否可重新导入，不把已提交写入误报为取消。 |
| 窗口关闭能触发取消并在结束后正常关闭 | STA WPF 自动化调用真实 `ExperimentWindow.Close()`；属于控件级测试，不是实体键鼠验收。 |
| 预期 I/O 失败与未知异常、日志等级、minidump | 同一测试类注入 IOException／未知异常；前者不生成 dump，后者使用 WindowsMiniDumpWriter 创建真实转储并校验，Fatal 升级保持事故关联。Debug／Release 分别断言日志过滤及敏感内容不进入普通日志。 |

## 异常与日志

- Debug：DEBUG、WARN、ERROR、CRITICAL；Release：仅 ERROR、CRITICAL。继续由共享 Logger 强制过滤，没有另设日志器或开放 Release 低等级日志。
- 正常取消记录 Debug；预期格式、存储、权限及预算失败记录 Error，不将它们当作崩溃。未知异常走共享异常报告器；进程致命异常由现有全局边界和进程外 CrashHost 记录 Critical、捕获 minidump。
- 新增事件只记录操作类别、目标槽位、样本序号或累计字符数，不记录 XML、SQL、参数、连接凭据或用户文件正文。
- 默认日志目录仍为 `%LOCALAPPDATA%\SqlXmlAnalyzer\log`。原始 dump 和基线只存本地；文档及验收摘要不是可公开发送原始数据的授权。

日志默认已开启，构建输出目录下没有 `LOG` 子目录是默认路径策略的结果。完整路径、Release 空日志和紧急日志排查见[诊断材料与故障恢复](release-materials/Diagnostics.md)。

## 验证记录

| 最终受测版本 | Debug | Release |
| --- | --- | --- |
| 完整解决方案 Rebuild，警告视为错误 | 0 警告、0 错误；退出码 0 | 0 警告、0 错误；退出码 0 |
| 全量 xUnit | 3674 通过、0 失败、0 跳过；退出码 0 | 3674 通过、0 失败、0 跳过；退出码 0 |
| 真实崩溃子进程及 cdb 校验 | 5/5 通过；退出码 0 | 5/5 通过；退出码 0 |

新增 27 项回归用例；最终 Debug 定向运行也是 27/27，无失败／跳过。崩溃案例分别为未处理托管异常、FailFast、StackOverflow、原生异常、子进程结束后的 FailFast；每例验证非零退出、CrashHost 成功、有效 minidump，以及 cdb 能读取异常代码、异常上下文和线程栈。它们是实际崩溃子进程，不是仅检查诊断接口是否被调用。

- 最终 Debug 崩溃验收（本地保留，未纳入本次源码提交）：`DOCS/verification/enhancement/G1/20260920T082527883Z-Debug/crash-acceptance.json`。
- 最终 Release 崩溃验收（本地保留，未纳入本次源码提交）：`DOCS/verification/enhancement/G1/20260920T082748019Z-Release/crash-acceptance.json`。
- 基线 `validation/final-commands.json`：每个最终命令及退出码；`final-full-Debug.trx`、`final-full-Release.trx`：最终全量测试；`targeted-final.trx`：最终定向测试。
- `validation/final-tested-sources.json`：9 个受测源码／测试文件的 SHA-256；所有最终验证结束后再次核对，哈希一致。两个崩溃验收 JSON 另绑定完整来源集合及相关二进制哈希。

首次针对性编译发现新增测试中的命名空间限定错误；只修正该限定，保留首次失败日志，没有删除或削弱断言。初版定向 24 项、Debug／Release 全量各 3671 项均通过；之后补充“预算与原始故障叠加”的三个用例及错误码保留，再执行上表最终验证。初版日志与结果保留，未冒充最终版本结果。

实际最终命令（`$configuration` 分别为 `Debug`、`Release`，`$results` 为上述基线的 `validation` 目录）：

```powershell
dotnet build SqlXmlAnalyzer.sln -c $configuration --no-restore --nologo -t:Rebuild -m:1 -warnaserror
dotnet test SqlXmlAnalyzer.Tests\SqlXmlAnalyzer.Tests.csproj -c $configuration --no-build --no-restore --nologo --logger "trx;LogFileName=final-full-$configuration.trx" --results-directory $results --logger 'console;verbosity=minimal'
pwsh -NoProfile -File DOCS/verification/enhancement/Run-CrashAcceptance.ps1 -Configuration $configuration
```

已核对原 tracked 差异和 staged 差异，与开工保存的补丁逐字节一致；本轮 9 个代码／测试文件在开工时均为未跟踪文件或不存在，使用其实际开工备份核对，不把原有未提交内容计作本轮修改。没有触碰同期验收工具的其他编辑。本轮 10 个文件（含本文）的回滚预检通过；未执行 `-Apply`。

## 真实 UI 与数据库边界

本次未完成真实桌面连续点击、物理 DPI、网络共享失联或真实数据库性能实验。WPF STA 测试、合成计划、FakeSession、以及崩溃子进程检查分别只证明各自执行的路径，不替代这些验收。

人工复验建议：

1. 从数据库证据／实验窗口快速打开不同大小的计划，再从主窗口打开文件；最后一次选择应保持，旧解析及错误不得覆盖它。A/B 同槽位最后请求生效，不同槽位互不取消。
2. 从较慢的合法档案路径导入／保存，执行取消或关闭；确认原有证据不被替换、忙碌状态结束后可再操作。保存完成后才取消时，已发布文件应仍显示成功并可导入。
3. 对累计证据超预算的实验核对 Partial、样本预算说明、未执行样本和来源缺失，再保存并重新导入；不可把预算未保留的 XML 当成完整证据。

## 只回滚本轮

基线目录中的 `Rollback-ThisRun.ps1` 默认只预检。它先检查所有当前文件必须等于本轮 `after-files.json`，备份必须匹配开工哈希，路径必须位于本工作区；任一检查失败即停止，保留后续编辑供手工合并。经用户明确选择 `-Apply` 才逐文件恢复开工原文，并删除本轮新建文件；不使用 HEAD、不操作索引、不递归删除目录，保留测试／诊断材料。本轮仅执行预检，不执行回滚。

后续文档更新已改变本文，原回滚预检应拒绝覆盖，不应修改旧基线哈希来绕过保护。若只撤销三项修复，应以该私有基线做逐文件合并，并保留后续文档和索引状态；不能直接撤销包含此前累计产品实现的整次发布提交。

## GitHub 提交前独立验证（2026-09-20）

用户明确选择范围 1：提交 265 个累计产品代码、测试、文档及复现脚本，保留 18 个独立 AutoQA 工具文件。此提交包含此前 F／A／B／C、UX-01～UX-03 及审查修复，不能将其全部归为上文的三项修复。没有新增 UX-04～UX-06 工作，也没有借提交更改诊断规则；累计实现原有的规则变化仍以对应阶段说明为准。

从已确认的暂存内容创建隔离工作区 `E:\sxa-verify-8f9fd146`，未复制原工作区的未跟踪文件、构建输出或日志。受测 Git 树为 `b5f8e0d1daa185cb03cd5b1bb89f4b569991f7ab`，本地验证快照为 `8f9fd14635db5c3b901fb9d8add692b9873421b0`。快照只供本地验证；分支提交在验证后另行创建。最终整理仅补充本文与文档索引，不改变受测源码、测试、项目文件或脚本。

| 本次隔离验证 | Debug | Release |
| --- | --- | --- |
| 完整解决方案 Rebuild，警告视为错误 | 0 警告、0 错误，退出码 0 | 0 警告、0 错误，退出码 0 |
| 全量 xUnit | 3674 通过、0 失败、0 跳过，退出码 0 | 3674 通过、0 失败、0 跳过，退出码 0 |
| TRX SHA-256 | `F9E5E563192C5D95B0EED344022E9341793091DBA4F6B9A3E04298FB61EE5EAF` | `6CF1CA6214954F9331107F0C9DA001B5EB31B7A34C907D84EAE5D6FC8805282D` |

实际命令（在隔离目录执行，`$configuration` 分别为 Debug／Release；`$results` 是本地发布基线的 `validation` 目录）：

```powershell
dotnet restore SqlXmlAnalyzer.sln --nologo
dotnet build SqlXmlAnalyzer.sln -c $configuration --no-restore --nologo -t:Rebuild -m:1 -warnaserror
dotnet test SqlXmlAnalyzer.Tests/SqlXmlAnalyzer.Tests.csproj -c $configuration --no-build --no-restore --nologo --logger "trx;LogFileName=publish-$configuration.trx" --results-directory $results --logger 'console;verbosity=minimal' --blame-hang --blame-hang-timeout 120s
```

两次全量运行均一次通过，没有重试或修改断言；结束时隔离目录源码状态为空。上文崩溃子进程验收是修复阶段的独立记录，本次提交前没有再次执行该组探针，也没有补做真实 UI、DPI 或数据库验收。

发布整理基线位于 `%LOCALAPPDATA%\Codex\SqlXmlAnalyzer\baselines\publish-review-fixes-20260920T164850`：包括批准清单、265 个文件的 Git blob 清单、文档更新前备份、暂存补丁及 `validation/commands.json`／`summary.json`／构建日志／TRX。`snapshot-files.json` 的 SHA-256 为 `37EDCB5DAAD10E5E44056E9E526DA9E010F8F0414069D8EB0CC0CE336E15A50D`。这些本地材料和原始转储不上传。

曾观察到原工作区 `publish.ps1` 的并发编辑；本次始终使用确认时的暂存版本验证，不覆盖该文件，也不将其后续编辑补入提交。验证脚本原有的 CRLF 字节按仓库证据属性保留；`git diff --check` 在将 CR 视为行尾后仍报告两个脚本的末尾空行，未为消除格式提示而重写历史证据脚本。

## 检索依据

本轮问题属于 .NET 异步任务、文件取消和诊断边界，Microsoft 一手文档已能说明关键行为，未用 SQL Server 社区结论替代代码与测试证据。

- [Microsoft：任务取消](https://learn.microsoft.com/en-us/dotnet/standard/parallel-programming/task-cancellation)：取消是合作协议，调用方请求取消后，被调用方仍须观察令牌。
- [Microsoft：取消异步任务](https://learn.microsoft.com/en-us/dotnet/csharp/asynchronous-programming/cancel-an-async-task-or-a-list-of-tasks)：令牌应传给实际执行的操作。
- [Microsoft：MiniDumpWriteDump](https://learn.microsoft.com/en-us/windows/win32/api/minidumpapiset/nf-minidumpapiset-minidumpwritedump)：尽可能采用进程外捕获，并同步 DbgHelp 调用。
- [CommunityToolkit AsyncRelayCommand 固定提交](https://github.com/CommunityToolkit/dotnet/blob/b135626dd54d33b8f05f2ff31591592c004aa848/src/CommunityToolkit.Mvvm/Input/AsyncRelayCommand.cs)：异步完成后仍核对当前任务身份。通过 GitHub 插件检索定位，文件读取遇传输错误后读取同提交公开原文；仅参考模式，没有引入其依赖或复制整套命令框架。
