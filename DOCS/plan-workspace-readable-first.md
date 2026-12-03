# 执行计划工作区：可读优先、事实优先（PW-01～PW-05）

日期：2026-09-11。本文定义本轮桌面实施行为；最新修复与验证见[小计划完整性记录](verification/plan-workspace-redesign/small-plan-completeness.md)。此前结果分别保留于[导航加固记录](verification/plan-workspace-redesign/navigation-hardening.md)和[初版验证记录](verification/plan-workspace-redesign/readable-first-validation.json)。人工待验项独立记录在[PW 验收矩阵](verification/plan-workspace-redesign/acceptance-matrix.md)。历史分页截图不作为本轮可读性证据。

## 范围与依据

继续使用 WPF＋Nodify，标准卡片为 260×88 DIP，可切换 140×92 DIP 紧凑卡片，两者均保留 13 DIP 标题和主题提示框。复用现有迭代布局、完整计划身份、指标事实及审核流程。CLI、规则 ID、默认严重度、XML 解析和报告序列化契约不变；死锁、A/B 整体改版以及 PW-06 在线采集／实验历史不在本轮范围。

- [Microsoft Showplan XSD](https://schemas.microsoft.com/sqlserver/2004/07/showplan/sql2022/showplanxml.xsd)：QueryPlan 与 RelOp 分别拥有属性和警告，不能把查询级信息当成首个算子问题。
- [SSMS 计划分析](https://learn.microsoft.com/en-us/sql/relational-databases/performance/analyze-an-actual-execution-plan)：按语句、问题场景、算子和证据调查。
- [Microsoft Support 优化器超时](https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/performance/troubleshoot-optimizer-timeout-performance)及[查询耗时排查](https://learn.microsoft.com/en-us/troubleshoot/sql/database-engine/performance/troubleshoot-slow-running-queries)：观察到标记不等于确认根因，CPU、elapsed 和 wait 需要保留各自口径。
- [Plan Explorer Results](https://documentation.solarwinds.com/en/success_center/sqlsentry/content/planexplorer/results.htm)：参考 Ctrl＋滚轮手势和指标切换；布局尺寸与默认策略是本项目自己的决定。
- [MSSQL 视口源码（固定提交）](https://github.com/microsoft/vscode-mssql/blob/87deede2b41274c9f37fc2248057f344a4a0dcf8/extensions/mssql/src/webviews/pages/ExecutionPlan/executionPlanViewport.ts#L22)：参考选择、定位和缩放职责分离。
- [Brent Ozar 公开案例](https://www.brentozar.com/archive/2025/10/query-plans-pop-quiz-answer-1-costs-are-garbage/)：估算成本可能与实际执行表现明显不同，不将其称为实测瓶颈或收益。

以上来源沿用实施前已核验材料，不声称本轮运行了竞品实机。商业与开源产品能力对照见[差距评估](plan-workspace-design-and-gap-assessment.md)。

## 默认布局与偏好迁移

首屏突出当前语句、计划图／热点、选中事实。问题默认收起，底部材料默认收起；没有选中算子时呈现当前语句／计划事实。问题为零不等于检查完整或计划健康。

| 实际工作区宽度 | 布局 |
| --- | --- |
| ≥1440 DIP | 图＋右侧事实；问题可停靠，净画布不足 640 DIP 时改为覆盖抽屉 |
| 1100–1439 DIP | 图＋临时收窄的右侧事实；问题使用覆盖抽屉，不覆盖保存的栏宽 |
| <1100 DIP | 图持续挂载并占满主区域；问题、详情使用互斥抽屉 |

抽屉关闭不重新载入图，也不重置比例或中心。侧栏开关具有可见文字和展开状态。“计划图／热点算子”仅一组入口，当前视图有选中颜色；“恢复默认布局与显示列”放在设置中，与横／纵排列分开。顶部简化为来源、语句和分析摘要；完整路径、配置指纹等进入来源详情。工作区高度低于 560 DIP 时顶部压缩为单行；收起的材料区不占标题行，通过“设置 → SQL、统计与证据”打开。

布局偏好版本升级至 2：首次从版本 1 迁移时关闭问题和材料、进入计划图，事实栏遵循响应式规则；保留栏宽、列配置、指标和排列方向。迁移结果原子保存，之后按用户保存的开关状态恢复，不反复重置。

验收测量 `NodifyEditor.ActualWidth/ActualHeight` 净画布，不能以含工具栏和范围导航的整个图控件代替。默认阅读时净画布高度目标为工作区的至少 65%；640×360 DIP 窗口须能完整显示一个 100% 选中卡片并继续导航。

## 两种图模式

| 模式 | 内容与操作 |
| --- | --- |
| 完整概览 | 当前 QueryPlan 全部拓扑；用 WPF 轻量绘制，不创建数千个 Nodify 卡片；独立坐标快照标记选择、阅读范围及折叠状态；密集命中先放大 |
| 分支阅读 | 当前 QueryPlan 不超过 64 个算子时，首次完整显示所有根和全部深度；大计划按根加三层输入、最多 64 卡片选取。显式阅读选中分支仅显示对应子树；均保留用户折叠，自动以 100% 进入 |

新计划默认分支阅读。完整概览不依赖当前切片改写的节点位置，也不因阅读折叠丢失完整拓扑。阅读切片只绘制真实内部边；“父级 / 未显示输入…”提供父算子和超出深度／卡片预算的输入，可搜索并进入，返回恢复上一阅读范围。全局 `Skip/Take` 不能定义分支。

小计划完整性修正来自 20 个算子的深层连接案例：原三层限制只呈现 7 个，本次改为完整 20 个和 19 条真实连接。紧凑模式缩窄卡片及间距，不缩小标题字号；偏好保存 `CompactNodes`，旧偏好默认保留标准样式。布局、连线、概览及定位使用同一套尺寸；边界按钮另保留 26 DIP 空间。完整性与紧凑模式的测试、截图见[小计划修复记录](verification/plan-workspace-redesign/small-plan-completeness.md)。

未显示输入直接在所属节点下方呈现“另有 N 个节点”。只有一个输入时直接下钻，多个输入打开仅包含该节点输入的可搜索列表；底部路径入口仍可查看全部边界与上游。边界按钮不是伪造的物理算子，不增加算子或连接数量。

`PlanGraphNavigationState` 保存完整 QueryPlan／Operator 身份、模式、分支根、各模式视口和返回记录。`PlanGraphSliceService` 负责连通选取、真实边和隐藏计数，布局继续使用现有迭代计算。源版本、加载版本和视口意图版本共同保证最新明确操作优先。

下钻和跨范围查找记入返回历史；普通选择、平移、缩放不增加记录。返回恢复分支、选择、中心和比例。临时展开只服务本次导航，不覆盖用户明确折叠偏好。成本分母和诊断数量始终来自完整事实，不随切片改变。

返回完整概览还须按历史根身份重建阅读切片元数据，同步阅读标记、祖先路径、边界入口及隐藏数量；跨 QueryPlan 时先恢复对应快照。此过程不创建阅读卡片、不启动分页布局任务。已被返回操作取消的旧分支提交必须继续受图／页版本校验约束。

“适应图”显式适应当前模式的范围：分支模式只适应当前阅读切片，可以缩小卡片，用于观察局部结构，不代表完整 QueryPlan；完整概览使用其独立视口。适应不是默认阅读动作。自动进入、选择、定位不得为了容纳整个分支而把文字缩小。

## 选择与输入职责

| 操作 | 行为 |
| --- | --- |
| 单击节点／热点行 | 选择并显示事实，不自动选择首条诊断，不缩放；窄窗不自动打开详情抽屉 |
| 双击节点／图中 Enter | 打开完整属性；查找框 Enter 仍为下一个结果 |
| Ctrl＋滚轮 | 围绕鼠标位置缩放 |
| 普通滚轮／Shift＋滚轮 | 纵向／横向平移；不拦截列表、属性和下拉框滚动 |
| 空白左拖 | 超过系统拖动阈值才捕获鼠标；松开、失捕获、窗口失活和卸载均收尾 |
| 100% | 保持视口中心并恢复比例 |
| 定位选中 | 保持比例，仅平移使卡片可见 |
| 阅读分支 | 以选中算子为根，必要时切换范围，以 100% 进入 |
| Alt＋左箭头／Esc | 返回上一个阅读范围／关闭抽屉、弹层或临时交互 |

节点不允许拖动改变自动布局。手势限定在计划图控件内，不修改共享的 Nodify 全局映射。节点获得焦点时只同步选择；方向键、查找和明确定位命令可平移到目标，不通过普通选择缩小卡片。

语句异步加载的同步初始化阶段属于展示提交，根节点自动选中不得回写为新的算子选择意图。`PlanWorkspaceUiActionService` 仅在该同步阶段保护回写，进入异步等待前释放保护；批量添加卡片期间的新点击、诊断选择和语句切换仍正常处理。完成后按最新 `SourceTarget` 恢复诊断／证据上下文；没有明确算子选择时保持语句事实。

## 诊断投影与事实详情

桌面从完整报告建立统一投影，不改写报告来迁就 UI。仅 `Scope=Operator` 且完整 `Location.Operator` 精确匹配的诊断计入所属徽标。Statement、QueryPlan、Document 保持原范围；引用节点的证据属于相关范围问题，不增加所属数量。缺失／无法解析身份显示范围待确认，禁止退回首节点。

SQL Server 原生算子警告独立呈现，查询计划警告归计划范围；自动折叠同时考虑真实所属诊断和原生算子警告。Skipped／Failed 完整保留在检查页，Failed 表示工具检查未完成。

`PlanDetailsSelection` 明确 Statement／Operator／Diagnostic／CheckRun 意图。节点事实包括对象、索引、实际及估算行数、读取行数、耗时和估算成本；无问题节点不显示空的原因、建议、证据表单。诊断详情先列指标与事实，再按可用数据显示可能原因、建议验证和适用条件；原始证据选择器及证据值、状态、来源独立呈现。证据定位保留诊断阅读上下文。

问题卡由对象或范围、标题、一条结构化关键事实组成，另列严重度、置信度和范围标签；索引卡使用结构化对象、键列、包含列和来源，不截取 DDL。候选关联不唯一时说明多项或未确认，不用表名猜测。完整 DDL 和审核流程保留。

行数和偏差复用 `PlanOperatorFactsService` 的可用性及可比性结果，区分未采集、无效和真实零值；不另写并行执行次数算法。估算成本和优化器影响均不称为实测收益。

统计页默认展示捕获参数和统计使用元数据；直方图未载入时明确显示缺失。教学模拟须显式启用。手工导入保留来源与关联说明，不能自动证明其与当前服务器或计划相同。

## 验证与记录

按“含义 → 阅读路径 → 操作”连续实施。针对性回归覆盖完整身份、混合范围和大量 Skipped、原报告不变、深链／宽扇出／多根、100／1000／5000 节点、返回历史、旧异步任务、指标缺失／零值和偏好迁移。

提交前执行 Debug／Release solution 强制重建，启用 `-warnaserror`，随后执行全部测试。生产 WPF 离屏矩阵覆盖浅／深色、1280×720／1366×768／1920×1080 和 100%／125%／150%／200% 等效 DIP；净画布、可读卡片、操作可达和绑定分开断言。

真实 Windows DPI、实体鼠标／键盘、屏幕阅读器及 DBA “选语句→找节点→读事实→看证据→返回”任务单独验收。未执行项必须保持待验。原始构建日志、TRX、探针临时项目放独立临时目录；正式文档只保存必要结果摘要和脱敏截图。
