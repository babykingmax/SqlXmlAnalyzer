# 小计划完整性与紧凑节点截图

2026-09-11，Release 生产 WPF 离屏渲染。输入为仓库内人工构造的六次左连接计划，20 个算子、19 条连接；不包含用户的原始 SQL 或对象信息。文件校验值和完整门槛见[验证清单](../small-plan-completeness-validation.json)。

- [标准模式，浅色](small-plan-standard-light.png)：完整显示 20 个算子；显式适应图会缩小文字，用于与紧凑模式比较。
- [紧凑模式，浅色](small-plan-compact-light.png)：140×92 DIP 卡片、13 DIP 标题，整张合成图在 1920×1080 DIP 窗口以 100% 显示。
- [紧凑模式，深色](small-plan-compact-dark.png)：相同拓扑和指标事实，检查主题文字及连接可读性。
- [紧凑模式，640×360 DIP](small-plan-compact-small-viewport.png)：保持 100% 阅读并完整显示选中卡片，可继续平移和导航，不要求整图在极小窗口内可读。
- [大计划的节点边界入口](large-plan-boundary.png)：1000 节点合成宽扇出计划，保留 64 卡片预算，根节点下方展示其余隐藏节点数量。
- [24 组净画布矩阵](layout-matrix.json)：浅／深色、1280×720／1366×768／1920×1080 及 100%／125%／150%／200% 等效 DIP。
- [标准模式尺寸](small-plan-False-metrics.json)与[紧凑模式尺寸](small-plan-True-metrics.json)：从生产 Nodify 编辑器直接测量净画布、布局边界和缩放。

本机实际显示器 DPI 为 100%；高缩放图由窗口 DIP 与位图倍率模拟。真实 DPI 切换、实体输入和用户调查任务仍待验，不以离屏通过替代。
