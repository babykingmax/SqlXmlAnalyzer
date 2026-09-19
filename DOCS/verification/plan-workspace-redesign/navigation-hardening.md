# PW 导航审查修复与加固

日期：2026-09-11。范围为审查确认的两处桌面导航缺陷及相邻异步状态保护；不修改 CLI、分析规则、XML 解析或报告契约。初版 3138 项测试及旧截图只代表[此前冻结版本](readable-first-validation.json)，不能替代本次验证。

## 修复

### P1：初始化覆盖诊断与证据

触发：新语句准备期间选中诊断，或从文档诊断导航到另一批次的证据。旧实现会在图初始化时选中根节点，通过 `NodeSelected → NavigateOperator` 清空诊断与证据。

现在 `PlanWorkspaceUiActionService` 在同步展示保护区内启动 `ApplyPreparedAsync`，异步等待前释放保护。自动根选择不回写用户意图；后续用户点击和语句切换照常生效。加载后继续依据最新 `SourceTarget` 提交事实及证据。没有用户选择时显示语句事实。

### P2：返回概览丢失原阅读范围

触发：从根分支进入概览，阅读另一分支后返回。旧实现仅恢复概览视口，阅读切片、范围标记及边界列表仍来自离开的分支；跨 QueryPlan 时切片还可能为空。

现在先按完整 QueryPlan 身份恢复快照，再由历史根、当前折叠和历史临时展开例外重建阅读元数据，通过 `ApplyReadingRange` 同步切片、标记和边界。此路径不生成 Nodify 卡片、不启动新的异步布局。返回前取消旧页，旧任务的源／页版本校验继续阻止迟到提交。

## 回归测试

新增 8 项测试用例，强化 1 项已有返回测试。首轮在未修复实现上运行 31 项针对性测试，7 项失败，命中两个已报告缺陷；修复并补齐输入加固测试后，同组 33 项通过。

| 场景 | 核对内容 |
| --- | --- |
| 首次异步加载 | 保持 Statement 详情、无伪造用户选中，图仍可见 |
| 准备期间选诊断，含连续替换语句 | 诊断、证据及完整目标身份保留；热点与属性一致 |
| 文档诊断跨批次证据 | 原诊断和完整证据集合保留，定位正确 QueryPlan／Operator |
| 卡片提交期间点击节点／切换语句 | Dispatcher 输入继续有效，不被持续 `_updating` 门禁吞掉；不用延时碰运气 |
| 概览→其他分支→返回 | 同时恢复视口、选择、切片键、边界、阅读标记及菜单数量 |
| 跨 QueryPlan，含旧分支未完成就返回 | 完整拓扑身份与阅读范围一致，迟到提交不能覆盖，卡片不超过 64 |

相关测试：`PlanWorkspaceAsyncInteractionTests`、`PlanGraphReadingArchitectureTests`。生产 WPF 探针增加初始语句事实断言，以及 100／1000／5000 节点的概览返回切片、边界、范围标记和视口断言。

## 检索依据

按本次问题性质优先查阅 Microsoft 官方与微软开源代码；这两处是 WPF 展示状态问题，没有引入 SQL Server 故障根因或规则结论。

- [Microsoft WPF threading model](https://learn.microsoft.com/en-us/dotnet/desktop/wpf/advanced/threading-model)：UI 工作由 Dispatcher 调度，异步等待允许后续输入继续处理。本次采用同步提交保护、等待前释放的做法是本项目基于事件链作出的修复决定，文档不直接规定该门禁实现。
- [Microsoft MSSQL 视口实现，固定提交](https://github.com/microsoft/vscode-mssql/blob/87deede2b41274c9f37fc2248057f344a4a0dcf8/extensions/mssql/src/webviews/pages/ExecutionPlan/executionPlanViewport.ts)：分别处理锚点缩放与保持比例的节点揭示。本次保留选择、阅读范围与视口各自职责；未复制代码或增加依赖。

2026-09-11 通过官方网页及 GitHub 原始源码直连读取核对；搜索工具连接失败后使用上述直接来源，未声称检索了不可用的社区或 CSS 案例。

## 验证记录

最终结果及文件 SHA-256 见[本次验证清单](navigation-hardening-validation.json)：

| 验证 | 结果 |
| --- | --- |
| Debug 全量强制重建／测试 | `-warnaserror`；0 警告、0 错误；3146 通过、0 失败、0 跳过 |
| Release 全量强制重建／测试 | `-warnaserror`；0 警告、0 错误；3146 通过、0 失败、0 跳过 |
| 针对性回归 | 33 通过，0 失败；新增 8 项用例 |
| Release 生产 WPF | 575 项断言，0 绑定错误；24 组浅／深色及等效 DIP 布局 |
| 提示框浅→深→浅 | 21 项断言通过，包含新增初始语句事实断言 |
| 净画布与阅读 | 高度占比最低 65.37%，阅读比例均为 100% |
| 源码与程序集 | 702 个冻结输入文件复验一致；测试副本、生产程序与记录中的程序集哈希一致 |

正式保存[初始语句事实、返回概览截图及布局矩阵](navigation-hardening-20260911/README.md)。本次原始构建输出、TRX、探针生成项目和全套截图集中放在 `%TEMP%/SqlXmlAnalyzer-PW-bugfix-20260911`；两个探针项目已移入其 `probe-projects` 子目录，原路径映射记录在 `probe-move-manifest.json`。正式目录不包含原始日志或构建产物。

真实 Windows DPI、实体鼠标／键盘、屏幕阅读器及 DBA 连续调查任务仍待人工验收；离屏窗口和路由事件不能代替这些项目。
