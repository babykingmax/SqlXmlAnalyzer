# PW-01～PW-05 生产 WPF 截图

2026-09-11，最终 Release 版本。源码指纹、构建和测试结果见[验证记录](../readable-first-validation.json)，全部 24 组等效布局的净画布尺寸见[矩阵](layout-matrix.json)。以下 21 张截图来自生产 MainWindow、ViewModel 和 XAML 的离屏渲染，使用合成计划；不代替真实 Windows DPI、实体输入或 DBA 任务验收。

| 场景 | 截图 |
| --- | --- |
| 默认工作区：语句、100% 计划图、节点事实 | [默认首屏](default-workspace.png) |
| 1920×1080，浅／深色 | [浅色](light-1920x1080-100.png)、[深色](dark-1920x1080-100.png) |
| 1366×768，100%／150% 等效比例 | [浅色 100%](light-1366x768-100.png)、[深色 150%](dark-1366x768-150.png) |
| 1280×720，200% 等效比例，选中卡片完整可见 | [浅色](light-1280x720-200.png)、[深色](dark-1280x720-200.png) |
| 问题按需展开，范围与置信度独立展示 | [问题导航](issues-navigation.png) |
| 热点与事实／诊断选择联动 | [热点算子](hotspots.png) |
| 明确进入原始 SQL／XML 证据 | [证据区](evidence.png) |
| 小窗口的大图分支以 100% 阅读 | [640×360 DIP 等效窗口](large-plan-small-viewport.png) |
| 分支范围、路径及输入入口 | [大图范围导航](large-plan-boundary.png) |
| 完整拓扑概览；极密区域不要求读取全部文字 | [100 节点](overview-100.png)、[1000 节点](overview-1000.png)、[5000 节点](overview-5000.png) |
| 显式适应当前范围，横／纵排列 | [平衡树水平排列](layout-balanced-horizontal-light.png)、[非均匀树垂直排列](layout-uneven-vertical-dark.png) |
| 统计来源及未载入直方图状态 | [浅色统计](statistics-light.png)、[深色统计](statistics-dark.png) |
| 随主题切换的节点提示框 | [浅色提示框](tooltip-light.png)、[深色提示框](tooltip-dark.png) |

5000 节点宽扇出概览适应窗口后呈密集结构线，选中位置保留最小轮廓。阅读使用独立的 100% 分支、查找与路径入口，不把概览缩小后的结构标记当作可读节点卡片。

统计页截图中的计划没有采集参数和统计使用记录，未自动生成分布曲线。教学模拟和手工直方图来源切换由针对性回归覆盖。原始日志、TRX、完整截图过程及生成的探针项目保留在验证记录指定的本机临时目录。
