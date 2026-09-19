# 执行计划工作区 UI 重构与验收

## PW-01～PW-05 本轮实施（2026-09-11）

实现规格见[可读优先、事实优先](../../plan-workspace-readable-first.md)，使用步骤见[用户指南](../../../UserGuide.md#2-执行计划工作区2026-09-11)，逐项要求与人工待验见[验收矩阵](acceptance-matrix.md)。最新修复与结果以[小计划完整性记录](small-plan-completeness.md)为准。

本次 Debug／Release 全量强制重建均启用 `-warnaserror`，0 警告、0 错误；各 3156 项测试通过。Release 生产 WPF 1607 项断言、提示框 21 项断言通过，0 绑定错误。20 算子合成计划紧凑模式在 1518×743 DIP 净画布内以 100% 完整展示，实际用户计划复验为 20 个节点、19 条连接、0 隐藏。详见[本次验证清单](small-plan-completeness-validation.json)及[截图](small-plan-completeness-20260911/README.md)。

此前导航加固阶段双配置全量强制重建均为 0 警告、0 错误，各 3146 项测试通过。该阶段 Release 生产 WPF 575 项断言及提示框 21 项断言通过，0 绑定错误；[阶段记录](navigation-hardening-validation.json)与[阶段截图](navigation-hardening-20260911/README.md)独立于本次小计划修复和下方初版记录。

以下为[初版冻结记录](readable-first-validation.json)：Debug／Release 均完成全量强制重建，`-warnaserror` 下 0 警告、0 错误；各 3138 项测试通过、0 失败、0 跳过。记录绑定当时的 702 个源码／工程输入文件，原始日志保留在独立临时目录；该成绩不自动继承给审查修复后的源码。

Release 生产探针通过 562 项断言，提示框浅→深→浅通过 20 项断言，0 绑定错误。24 组布局净画布高度最低 65.37%，选中卡片均在 100% 下完整可见。已保存[净画布矩阵](readable-first-20260911/layout-matrix.json)及[21 张代表性截图](readable-first-20260911/README.md)。该结论属于离屏自动验证，真实设备和专家任务继续待验。

默认展示语句、计划图／热点和事实，问题按需展开。小窗口抽屉保持图挂载；版本 2 布局偏好只迁移一次，保留栏宽、列、图指标和排列方向。

完整概览用轻量 WPF 显示全部 QueryPlan 拓扑；小计划（≤64 个算子）首次完整显示全部根与深度，大计划按 XML 顺序选取根加三层输入、最多 64 张卡片，自动以 100% 进入。节点下方显示隐藏输入与数量，边界和查找支持跨范围导航。最新修正与紧凑模式验证见[小计划完整性记录](small-plan-completeness.md)。

桌面诊断投影只把精确算子归属计入节点徽标，范围相关证据和原生警告分别呈现。节点先显示事实，诊断解释需要明确选择；没有问题时不展示空解释表单。参数统计默认展示已捕获事实，教学模拟主动启用，手工导入保留来源边界。

## 验证方法

```powershell
dotnet build SqlXmlAnalyzer.sln -c Debug -m:1 -t:Rebuild -warnaserror
dotnet test SqlXmlAnalyzer.Tests/SqlXmlAnalyzer.Tests.csproj -c Debug --no-build --blame-hang --blame-hang-timeout 120s
dotnet build SqlXmlAnalyzer.sln -c Release -m:1 -t:Rebuild -warnaserror
dotnet test SqlXmlAnalyzer.Tests/SqlXmlAnalyzer.Tests.csproj -c Release --no-build --blame-hang --blame-hang-timeout 120s
.\DOCS\verification\plan-workspace-redesign\Run-WpfProbe.ps1 -Configuration Release
```

探针使用真实 MainWindow、ViewModel 和生产 XAML。临时项目和输出默认进入独立系统临时目录，也可用 `-OutputDirectory` 指定本地证据目录。合成 SQL／计划、stdout、stderr、绑定日志和生成项目不自动写入正式文档；仅选取必要摘要和截图归档。

离屏矩阵覆盖浅／深色、1280×720／1366×768／1920×1080，以及 100%／125%／150%／200% 等效 DIP。当前探针测量 **Nodify 编辑器净画布**，断言 100% 选中卡片完整可见，分别验证概览完整性、分支上限、定位／返回、热点和证据。历史探针测量包含工具栏的图控件高度，其通过结论不能直接迁移到新标准。

大图生产探针为 100／1000／5000 节点宽扇出计划；深链与多根由拓扑和导航回归分别覆盖。深链测试不表示生产 XML 深度保护被放宽。任务耗时包含分析、调度等待、导航及截图，不是渲染器或 SQL 执行性能基准。

真实 Windows DPI、实体鼠标／键盘、屏幕阅读器和 DBA 调查任务单独待验。当前工具未提供原生桌面输入接口；软件位图缩放和自动路由事件不能冒充实体操作。

## 历史证据边界

2026-09-10 的 Debug／Release 各 3066 项测试、24 组离屏矩阵和 1284 项几何断言保留为历史记录。旧 640×360 DIP 的 64 节点页缩至约 0.1666%，属于可读性失败，保留[反例截图](runs/20260910T234426-Release/large-plan-small-viewport.png)。本轮以可读分支重新验证，不删除或重新解释旧失败。

此前源码提交 d3c92c2 的独立检出结果见[publish-validation.json](publish-validation.json)，与本轮未提交工作树结果分开。旧临时文件后续已移动到本机 `_local-temp-archive/20260911-102143`，清单见该目录的 move-manifest.json；该目录不提交。历史 DUMP 测试停滞与带诊断复跑通过均保留，不能称其实现已修复。

## 工作区重构阶段的历史自动化结果

验证日期：2026-09-10。

| 验证 | 结果 |
| --- | --- |
| Debug 解决方案构建 | 0 警告、0 错误 |
| Release 解决方案构建 | 0 警告、0 错误 |
| Debug 全量测试 | 3034 通过、0 失败、0 跳过 |
| Release 全量测试 | 3034 通过、0 失败、0 跳过 |
| 最终 Release WPF 探针 | 70 项断言通过；24 组布局；0 绑定错误 |
| 图控件高度比例 | 矩阵最小 67.25%，包含图工具栏及分页导航 |
| 大图导航 | 100 / 1000 / 5000 节点均正确定位末页、查找；每页不超过 64 节点 |
| 差异空白检查 | 本轮涉及的已跟踪文件 `git diff --check` 通过 |

该阶段全量测试摘要及 TRX 校验值见 [test-results.json](test-results.json)，截图与运行断言见 [20260910T230136-Release](runs/20260910T230136-Release/verification.json)。这些是工作区重构阶段的历史记录；后续节点优化阶段数据见 [graph-polish.md](graph-polish.md)。所有过程目录保留原始结果，任何一组截图都不能单独关闭可用性验收。

代表性截图：

- [浅色 1920×1080](runs/20260910T230136-Release/light-1920x1080-100.png)
- [深色 1920×1080](runs/20260910T230136-Release/dark-1920x1080-100.png)
- [深色 1366×768](runs/20260910T230136-Release/dark-1366x768-100.png)
- [1280×720 / 200% 等效布局](runs/20260910T230136-Release/light-1280x720-200.png)
- [热点算子](runs/20260910T230136-Release/hotspots.png)
- [证据与原始 SQL / XML](runs/20260910T230136-Release/evidence.png)
- [大图末页和跨页入口](runs/20260910T230136-Release/large-plan-boundary.png)

回归覆盖包括：一个真实问题与 2000 条 Skipped 并存、检查失败与 SQL 严重度分离、跨批次相同 NodeId 的证据定位、等价列表项刷新保持证据、实际零值及不可比较数据、折叠后适应图、键盘折叠事件、异步分页替换与取消、热点默认顺序/排序/列配置恢复以及深浅色选中与严重度样式。

## 节点提示框背景调整（2026-09-10）

节点提示框原先继承 MaterialDesign 的深色背景，同时使用工作区正文颜色，导致浅色主题下出现暗底暗字。现在使用计划图局部提示模板：浅色背景 `#F8FAFD`、深色灰蓝背景 `#364150`，文字随主题切换，并添加 1 DIP 边框、圆角及 12 DIP 内边距。

Debug / Release 解决方案构建均为 0 警告、0 错误；本次 Debug 全量测试 3034 通过，TRX 位于 `.tmp.plan-ui-test-results/plan-tooltip-debug.trx`。已打开真实节点 ToolTip 验证浅色→深色→浅色切换，0 绑定错误，并保存离屏截图：[浅色](runs/20260910T231111-Debug/tooltip-light.png)、[深色](runs/20260910T231111-Debug/tooltip-dark.png)、[验证结果](runs/20260910T231111-Debug/tooltip-verification.json)。

仅复查提示框时可运行：

```powershell
.\DOCS\verification\plan-workspace-redesign\Run-WpfProbe.ps1 -Configuration Debug -TooltipsOnly
```
