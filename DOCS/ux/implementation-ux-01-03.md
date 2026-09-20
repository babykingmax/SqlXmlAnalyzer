# UX-01～UX-03 实施与验收记录

日期：2026-09-20（Asia/Taipei）。对应[第一阶段优化方案](/E:/SqlXmlAnalyzer/docs/ux/optimization-plan.md)。本轮仅实施死锁流程：导入 → 受害者 → 等待关系与参与者 → SQL/XML → 已有诊断建议。

## 1. 开工前可恢复基线

本轮以开工时的实时工作区为基线，包含用户原有未提交内容，不以 HEAD 替代工作区。

- 分支：`codex/imp-0-19-enhancements`；HEAD：`b33cf580f269e080f00a3e154cfef5b62f7cefb4`。
- 保存时间：2026-09-20 14:01:52 +08:00；94 个已跟踪文件改动，1079 个未跟踪文件；暂存区无差异。
- 本地基线目录：`C:\Users\Administrator\AppData\Local\Codex\SqlXmlAnalyzer\baselines\ux-01-03-20260920T140151-8b1066e0`。未加入仓库，未上传。
- `metadata.json`、`status-before.txt`、`untracked-before.txt`、`tracked-before.txt`：分支、提交、差异名称和文件清单。
- `staged.patch`、`unstaged.patch`：分别保存完整 binary/full-index diff；大小为 0 和 369009 字节。
- `before/`、`files.json`：修改前原始字节及 SHA256；新增文件明确记录 `Existed=false`。扩大文件集合时先补基线，每次写入前检查预期哈希。
- `after/`、`final-manifest.json`：最终本轮文件及前后 SHA256；`Rollback-Turn.ps1`：仅撤销本轮修改。保留阶段构建、测试及失败日志。

已读取当前根目录 AGENTS.md 和优化文档；继续使用 `git ls-files` 定位必要代码，没有重做全项目审查或递归扫描生成目录。没有暂存、提交、推送、清理或重置用户工作。

## 2. 三项实现结果

| 目标 | 本轮行为 | 正确性边界 |
| --- | --- | --- |
| UX-01 | 进程列表增加文字角色、ECID、完整进程 ID；列出全部可定位受害者，提供显式“定位受害者”；首次事件图提交后选择源顺序中的首个已知受害者 | 使用事件内实际进程对象和 Id，不按 SPID 合并；未采集受害者时不猜测；迟到渲染或用户已作出的选择不会被默认选择替换 |
| UX-02 | 单击更新选择与高亮；超过系统拖动阈值才移动且保留拖前选择；双击选中并打开证据一次；图边和关系列表可以选择，提供“查看等待者／持有者／资源”入口 | 直接投影已有 EdgeId 和 LinkId；完整等待边与原始单端链接分开标明，不补配 owner/waiter；回调捕获原事件对象并拒绝旧事件回调；普通选择不调整视口 |
| UX-03 | 底部 SQL/inputbuf、executionStack、XML 三页签，可调高和收放；SQL 默认不换行，可切换并完整复制；右侧区分“当前选择”和“诊断建议”；宽窗有侧栏分隔条，窄窗使用死锁视图内部互斥抽屉 | 每个阅读器标明事件、文件/内存来源、进程和 XML 路径；inputbuf 与栈不相互替代；缺失内容明确说明，不使用旧对象或旧事件内容；图始终挂载，收放和页签不改变选择与视口 |

“当前选择”展示原始属性及缺失说明，不把未采集的属性显示为正常或 0。诊断建议继续使用已有格式化器，保留依据、置信度和限制；手动选择后，明确提示保留的诊断与当前对象不是同一个选中证据。

新增流程支持 Tab、列表方向键和按钮 Enter/Space；图节点 Space 选择、Enter 打开证据，关系边标签可键盘选择。局部 F6 焦点循环包含关系、诊断和证据，端点跳转后焦点移到新对象事实。分隔条支持键盘调整。没有更改全局快捷键或滚轮语义。

只有“定位选中／定位受害者”居中视口，保持缩放；“适屏”及既有主动缩放手势可以改变缩放。初始事件图沿用原有初始适屏逻辑。

## 3. 修改文件及必要性

| 文件 | 必要性 |
| --- | --- |
| [DeadlockWorkspaceViewModel.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.cs) | 连接默认选择的生命周期、来源名和原有选择通知；保留现有解析与公共证据结构 |
| [DeadlockWorkspaceViewModel.Presentation.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Presentation.cs)（新增） | 受害者、SPID/ECID/进程身份、来源摘要及显示通知 |
| [DeadlockWorkspaceViewModel.Relations.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Relations.cs)（新增） | 应用层关系行投影、选择及明确的端点跳转；不修改共享图模型 |
| [DeadlockWorkspaceViewModel.Evidence.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Evidence.cs)（新增） | 从当前原始来源索引显示 SQL、frame、XML 及缺失状态 |
| [DeadlockProcessRoleConverter.cs](/E:/SqlXmlAnalyzer/Converters/DeadlockProcessRoleConverter.cs)（新增） | 在保留原始进程 ItemsSource 的前提下显示角色与 ECID |
| [DeadlockAnalysisUiActionService.cs](/E:/SqlXmlAnalyzer/Services/DeadlockAnalysisUiActionService.cs) | 图提交后完成当前事件的首次选择 |
| [DeadlockWorkspaceUiActionService.cs](/E:/SqlXmlAnalyzer/Services/DeadlockWorkspaceUiActionService.cs) | 关系详情联动与显式定位；复用现有对象、边高亮 |
| [DeadlockNodeInteractionBinder.cs](/E:/SqlXmlAnalyzer/Services/DeadlockNodeInteractionBinder.cs) | 接入单击、阈值拖动、双击、键盘及旧对象校验 |
| [DeadlockNodePointerInteraction.cs](/E:/SqlXmlAnalyzer/Core/Services/DeadlockNodePointerInteraction.cs)（新增） | 局部手势判定，可独立验证；不包含图计算 |
| [DeadlockGraphElementUiActionService.cs](/E:/SqlXmlAnalyzer/Services/DeadlockGraphElementUiActionService.cs) | 接入现有边 LinkId 的选择入口和节点证据入口 |
| [MainWindow.Services.cs](/E:/SqlXmlAnalyzer/MainWindow.Services.cs) | 仅为死锁图服务传入选择、关系、打开证据回调；保留原有用户改动 |
| [DeadlockWorkspaceView.xaml](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml) | 身份列表、关系、详情分工、证据区与主题资源 |
| [DeadlockWorkspaceView.xaml.cs](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml.cs) | 局部抽屉、面板与证据高度、焦点及明确操作入口 |
| [DeadlockWorkspaceUxTests.cs](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs)（新增） | 身份、原始证据、缺失、失败、部分输入和跨事件验证 |
| [DeadlockNodePointerInteractionTests.cs](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockNodePointerInteractionTests.cs)（新增） | 点击/拖动/双击状态、捕获丢失、键盘与旧节点验证 |
| [DeadlockWorkspaceUxLayoutTests.cs](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxLayoutTests.cs)（新增） | WPF 绑定、面板、视口保持、关系高亮、迟到及取消结果验证 |
| 本文（新增） | 本轮实施、验收边界和回滚说明 |

没有修改 UX-04～UX-06、解析/环计算、诊断规则、严重度、原始身份、报告、CLI、Host、插件契约、项目依赖或配置。图固定颜色仍为后续 UX-06；本轮只为新增控件/焦点使用现有主题资源。

## 4. 构建与自动化验证

工作目录均为 `E:\SqlXmlAnalyzer`，日志在本地基线目录。

各块构建命令：`dotnet build SqlXmlAnalyzer.sln --no-restore --nologo -v:minimal`。各块测试命令：

```powershell
# UX-01：44 通过
dotnet test SqlXmlAnalyzer.Tests\SqlXmlAnalyzer.Tests.csproj --no-build --no-restore --nologo --filter "FullyQualifiedName~DeadlockWorkspaceUxTests|FullyQualifiedName~WorkspaceSelectionTests|FullyQualifiedName~WorkspaceSelectionHardeningTests|FullyQualifiedName~DeadlockGraphPlacementServiceTests" --logger "console;verbosity=minimal"
# UX-02：55 通过
dotnet test SqlXmlAnalyzer.Tests\SqlXmlAnalyzer.Tests.csproj --no-build --no-restore --nologo --filter "FullyQualifiedName~DeadlockWorkspaceUxTests|FullyQualifiedName~DeadlockNodePointerInteractionTests|FullyQualifiedName~WorkspaceSelectionTests|FullyQualifiedName~WorkspaceSelectionHardeningTests|FullyQualifiedName~DeadlockGraphSelectionServiceTests|FullyQualifiedName~DeadlockGraphEdgeServiceTests" --logger "console;verbosity=minimal"
# UX-03 与执行计划回归：最终短窗用例加入前 92 通过
dotnet test SqlXmlAnalyzer.Tests\SqlXmlAnalyzer.Tests.csproj --no-build --no-restore --nologo --filter "FullyQualifiedName~DeadlockWorkspaceUx|FullyQualifiedName~DeadlockNodePointerInteractionTests|FullyQualifiedName~WorkspaceSelectionTests|FullyQualifiedName~WorkspaceSelectionHardeningTests|FullyQualifiedName~PlanWorkspaceVisualLayoutTests|FullyQualifiedName~PlanWorkspaceAsyncInteractionTests" --logger "console;verbosity=minimal"
# 最终短窗修正：7 通过
dotnet test SqlXmlAnalyzer.Tests\SqlXmlAnalyzer.Tests.csproj --no-restore --nologo --filter "FullyQualifiedName~DeadlockWorkspaceUxLayoutTests" --logger "console;verbosity=minimal"
# 最终完整验证
dotnet build SqlXmlAnalyzer.sln --nologo -v:minimal
dotnet test SqlXmlAnalyzer.Tests\SqlXmlAnalyzer.Tests.csproj --nologo --logger "console;verbosity=minimal"
```

最终构建：0 警告、0 错误，退出码 0。最终版全量测试：**3647 通过、0 失败、0 跳过**，退出码 0，测试耗时 2 分 14 秒；含本轮新增 18 个用例。最终日志：`final-verified-build.log`、`final-verified-tests.log`。此前版本全量 3646 通过，之后加入短窗用例及局部修正，再次完成上述最终验证。

样本先核对 XML 再建立期望：

| 场景 | 独立来源事实与覆盖 |
| --- | --- |
| 多受害者及并行线程 | `imp13_overlapping_deadlock.xdl` 明确标注为合成回归夹具；victim-list 为 a/c；a、b 同 SPID 51，ECID 分别为 0/1；测试字面断言这些 XML 事实 |
| 同名资源及关系 | key-ac、key-cb 同对象/索引名；key-ac 的 owner=c、waiter=a、X/X；exchange-ab 没有锁模式；核对具体 XML 元素、路径、LinkId 数量与实际高亮 |
| 多事件、旧内容清理 | `deadlock_multiple_events.xdl` 第二事件为 p3/p4、受害者 p3；保留源事件编号；旧节点/关系/迟到渲染不能覆盖新事件 |
| 原始 SQL、栈、缺失 | a 的 inputbuf 和 frame 文本都是 SELECT synthetic；b 无栈；多事件样本无 inputbuf；核对实际来源路径与空状态 |
| 长 SQL/长对象名 | 测试内明确合成 24000 字符 SQL 和 1500 字符对象名，按输入字符串断言完整保留；未声称为生产采集 |
| 空输入、取消、失败、部分输入 | 空/取消读取没有事件；人为失败清空证据；合成 XE 第一事件为空、有效第二事件仍保留 Index=2 和 Partial；受控异步完成与取消不覆盖当前选择 |
| 手势与键盘 | 点击抖动不移动，越过阈值为拖动且抬起不选择，双击仅一个打开动作；键盘选择原始对象；关系边标签键盘选择仅高亮相应 LinkId |
| 布局及计划回归 | 1500×800、800×520、640×360 DIP 的 STA 布局检查；主题资源替换、SQL 换行、页签收放、侧栏和视口保持；计划工作区布局与异步回归及全量测试 |

布局测试为隔离 STA 测试，使用既有测试方式满足播放控件的应用级样式依赖；不代表生产主题外观、实体 DPI、鼠标精度、无卡顿或真实可用性验收。大图连续浏览和真实窗口配置仍须人工检查。

定向修复记录：编译中发现的命名空间/新关键字冲突已按编译信息修正；隔离 WPF 测试缺少播放控件样式依赖，补齐测试宿主依赖后通过。640×360 DIP 新用例发现证据区展开时画布仅 39.64 DIP 高，第一次局部修复在短窗中为图与工具栏预留 160 DIP，原有“画布大于 60 DIP”断言保留并通过；小窗阅读器以 80 DIP 验证调高，大窗以 140 DIP 验证。没有跳过失败或降低身份/证据断言。所有已定位自动化失败均已解决，未超过同一失败最多两轮的限制。

## 5. 当前版本真实 Windows UI：未验证

环境有 Windows WPF 运行时，编译、STA 控件和测试可执行。本轮使用 [computer-use 技能](/C:/Users/Administrator/.codex/plugins/cache/openai-bundled/computer-use/26.915.31945/skills/computer-use/SKILL.md) 的 `@oai/sky` 尝试启动桌面应用；调用及一次恢复尝试均返回 `GetCursorPos failed: 拒绝访问。 (0x80070005)`。没有改用未授权的桌面输入通道。

**真实 UI 验收 BLOCKED / 未验证**：不能完成连续键鼠操作，也没有本轮真实前后截图。实际显示分辨率、Windows 缩放比例、应用窗口像素尺寸、主题均未采集；不能用上述 DIP 测试尺寸或历史截图填充这些字段。

人工验收记录表（执行时填实际值，而非建议值）：

| 屏幕分辨率 | Windows 缩放 | 窗口外框/工作区尺寸 | 主题 | 样本及 SHA256 | 前后截图 |
| --- | --- | --- | --- | --- | --- |
| 未采集 | 未采集 | 未采集 | 未采集 | 执行时记录 | 本轮无 |

建议人工步骤与预期：

1. 在隔离副本中保留当前工作区内容，以本地 `before/` 覆盖本轮原有文件并移除本轮新增应用/测试文件，即可得到开工前版本；不要对当前工作区执行回滚来取“之前”截图。前后使用同一份样本和相同实测窗口配置，记录样本哈希。截图仅保存本地，避免附带真实敏感 SQL。
2. 启动当前版本，打开 `imp13_overlapping_deadlock.xdl`。预期列表显示 a/c 为受害者，a/b 的 SPID 同为 51、ECID 分别为 0/1；初选 a。选择 c，再切回 a；只有点击“定位”时才居中，缩放不变。
3. 单击 b：选择/详情/高亮切至 b，节点位置和视口不变。在保留 a 选择时拖动 b：越过系统阈值才移动 b，仍选 a，不弹证据。双击 b：选择 b 并打开证据一次，无适屏。用 Tab、Space、Enter 重走节点路径。
4. 从 a 的关系列表选 key-ac 的等待依赖，确认 owner=c、waiter=a、X/X；打开 XML 核对 key-ac。点击“查看持有者”到 c，选择 key-cb，核对它虽然同名却为另一个原始资源。图边单端 LinkId 只显示该 owner/waiter 事实，不自动填另一端。
5. 展开、调高、收起证据并切换三页签；预期保持图的位置、缩放、对象和当前页签。a 的栈有 frame；b 没有栈时显示缺失，不残留 a 的 frame。选资源时 SQL 提示先选进程。长 SQL 默认水平滚动，可换行，Ctrl+A/C 完整复制；长对象名在事实和 XML 可完整读取。
6. 在当前选择页和诊断建议页切换，选择已有诊断及证据；预期依据与限制保留，手动选择另一个对象后提示当前保留诊断不等于选中证据。
7. 打开 `deadlock_multiple_events.xdl` 并快速切换，期间操作取消；预期当前事件明确，旧关系/SQL/XML 不出现在新事件，迟到结果不恢复旧选择。再检查空文件、无受害者、缺失 inputbuf/stack、读取失败和部分结果提示。
8. 记录实际配置后，在宽窗/短窗、深浅主题和适用的 Windows 缩放比例下重复；窄窗侧栏互斥且图不重建，分隔条及焦点可见。使用经脱敏的大图检查连续浏览与操作耗时。最后打开既有 `.sqlplan`，重走语句→诊断→算子→属性/SQL 流程确认未受影响。

真实鼠标阈值、双击次数、焦点返回、物理 DPI/主题对比度、大图耗时及完整 DBA 连续流程均保持“未验证”，直到上述操作留有记录。

## 6. 已知限制与安全回滚

- 未发现本轮新增的错误分析结论、数据泄露或崩溃问题；此结论仅覆盖本轮实现和测试，不是完整安全审计。
- 真实 UI 的最小阻塞复现：通过本会话 `@oai/sky` 执行应用启动，报上述 GetCursorPos 访问拒绝。恢复交互桌面会话后按第 5 节复验，无需扩大应用改动。
- 不自动连接数据库或执行 SQL/XML/建议内容。受害者及关系只来自当前事件原有事实。
- UX-04～UX-06 仍留待后续，不自动进入下一轮。

仅撤销本轮修改的脚本位于本地基线目录。先退出应用并保存编辑器内容，执行无写入预检：

```powershell
& 'C:\Users\Administrator\AppData\Local\Codex\SqlXmlAnalyzer\baselines\ux-01-03-20260920T140151-8b1066e0\Rollback-Turn.ps1'
```

确实需要撤销时，在同一命令末尾加 `-Apply`。脚本核对分支/HEAD、每个当前文件的最终 SHA256 及 `before/` 哈希，全部预检通过才开始恢复；写入每个文件前再次校验。已存在文件恢复为开工前字节，包括用户原有未提交修改；仅删除本轮新建文件。不会改暂存区或其他路径，也不会执行 reset/clean。若后来有编辑或提交，脚本报 CONFLICT/基线改变并停止；应保留现场，按 `before/` 和 `after/` 人工合并，不能强制覆盖。

交付前仅执行脚本预检，未执行实际回滚。最终工作区为 101 个已跟踪文件改动、1088 个未跟踪文件；本轮修改 8 个既有文件（其中 MainWindow.Services.cs 原本已修改），新增 8 个代码/测试文件及本文。排除本轮 8 个跟踪路径后，跟踪 diff 与开工前一致；暂存 diff 一致；未跟踪清单仅新增本轮 9 个文件。未发现并发修改冲突。
