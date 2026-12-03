# UX-01～UX-03 第三阶段独立验收记录

审查日期：2026-09-20，Asia/Taipei。本次记录从 14:39 开始，针对当前工作区与第二阶段开工前备份的差异。开始审查及落盘前，本文件均不存在；没有替换历史验收记录。

**结论：本轮差异的代码审查未发现已确认的阻塞缺陷；独立构建及全量测试通过。真实 Windows UI 验收被桌面通道权限错误阻塞，尚不满足 UX-01～UX-03 完整验收条件。可以交给用户按本文步骤实测，但不能标记为完整验收通过。**

本阶段只新增本文及本地验证日志、构建产物和哈希材料。未修改应用、测试、依赖、配置或既有基线，未自动修复，未进入 UX-04～UX-06，未执行回滚脚本，也未暂存、提交、推送或清理工作区。

## 1. 审查对象、基线与实际差异

已阅读当前适用的 [AGENTS.md](/E:/SqlXmlAnalyzer/AGENTS.md)、[优化方案](/E:/SqlXmlAnalyzer/docs/ux/optimization-plan.md)和[实施记录](/E:/SqlXmlAnalyzer/docs/ux/implementation-ux-01-03.md)。使用 git ls-files 定位源码及必要调用链，没有递归扫描生成目录或开展全项目审查。

| 项目 | 本次独立核对结果 |
| --- | --- |
| 工作区 | E:\SqlXmlAnalyzer |
| 分支 | codex/imp-0-19-enhancements |
| HEAD | b33cf580f269e080f00a3e154cfef5b62f7cefb4 |
| 审查开始时状态 | 101 个已跟踪文件有差异，1088 个未跟踪文件；暂存区为空 |
| 第二阶段开工前状态 | 基线记录为 94 个已跟踪文件有差异、1079 个未跟踪文件，暂存区为空；不以 HEAD 代替这份工作区基线 |
| 第二阶段基线目录 | C:\Users\Administrator\AppData\Local\Codex\SqlXmlAnalyzer\baselines\ux-01-03-20260920T140151-8b1066e0 |
| 本次验证材料目录 | C:\Users\Administrator\AppData\Local\Codex\SqlXmlAnalyzer\reviews\ux-01-03-20260920T143920 |

比较方法及边界：

1. 阅读 metadata.json、files.json、final-manifest.json、tracked/untracked/status 清单、staged.patch、unstaged.patch、before/ 与 after/，以 before/ 原始字节对比当前文件。files.json 的 19 项是备份候选集合，final-manifest.json 的 17 项才是实际交付集合；另两项 DeadlockSelectionUiActionService.cs、DeadlockGraphRenderUiActionService.cs 没有本轮差异。
2. 17 项的当前 SHA256 全部等于记录的 AfterSha256；before/ 中 8 个原有文件、after/ 中 17 个文件的哈希均与清单吻合。当前没有识别到这 17 项在交付后的后续编辑。9 个新增项记录为开工前不存在，没有删除项。
3. 除去本轮路径后，当前已跟踪文件的完整 binary/full-index 补丁与基线 unstaged.patch 的对应部分一致；比较时仅规范化补丁文本换行。暂存补丁与基线同为空。这不是仅比较文件数量，也不是把全部 git diff HEAD 归入本轮。
4. 未跟踪文件名称差集恰为下表 9 个新增项。**原有 1079 个未跟踪文件没有完整的开工前内容哈希，无法独立确认这些文件的内容均未变，也无法对潜在内容变化进行阶段归属。** 当前补录的哈希不能弥补这项历史证据缺口。
5. 分支、HEAD 和暂存区的当前状态支持“交付仍未提交、未暂存”的结果；静态记录不能证明实施期间从未发生过任何临时 Git 操作。回滚预检日志记录了 DRY RUN OK，脚本默认分支确实在写入前退出；本次只读脚本和日志，未执行脚本。未观察到已经回滚的文件状态。

完整前后与当前哈希保存在 [reviewed-files.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/reviewed-files.json)；范围比较结果在 [scope-verification.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/scope-verification.json)。材料仅保存在本地，没有改写旧基线。

### 17 个文件的归属与必要性

以下“修改”均相对于第二阶段开工前内容；其中 MainWindow.Services.cs 开工前已有用户改动，未把那些改动计入本轮。

| 文件 | 差异类型 | 本轮作用 |
| --- | --- | --- |
| [DeadlockWorkspaceViewModel.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.cs) | 修改 | 首次选择生命周期、来源名及展示通知 |
| [DeadlockWorkspaceViewModel.Presentation.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Presentation.cs) | 新增 | 受害者集合、SPID/ECID/进程 ID 与当前对象摘要 |
| [DeadlockWorkspaceViewModel.Relations.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Relations.cs) | 新增 | 已有 EdgeId/LinkId 的展示投影和端点入口 |
| [DeadlockWorkspaceViewModel.Evidence.cs](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Evidence.cs) | 新增 | inputbuf、executionStack、XML 的来源及缺失显示 |
| [DeadlockProcessRoleConverter.cs](/E:/SqlXmlAnalyzer/Converters/DeadlockProcessRoleConverter.cs) | 新增 | 保留原进程实例的角色与 ECID 显示 |
| [DeadlockAnalysisUiActionService.cs](/E:/SqlXmlAnalyzer/Services/DeadlockAnalysisUiActionService.cs) | 修改 | 图提交完成后执行受保护的初选 |
| [DeadlockWorkspaceUiActionService.cs](/E:/SqlXmlAnalyzer/Services/DeadlockWorkspaceUiActionService.cs) | 修改 | 关系高亮、选择同步、显式定位 |
| [DeadlockNodeInteractionBinder.cs](/E:/SqlXmlAnalyzer/Services/DeadlockNodeInteractionBinder.cs) | 修改 | 手势、键盘、原对象捕获及过期回调保护 |
| [DeadlockNodePointerInteraction.cs](/E:/SqlXmlAnalyzer/Core/Services/DeadlockNodePointerInteraction.cs) | 新增 | 单击、拖动、双击的局部状态判定 |
| [DeadlockGraphElementUiActionService.cs](/E:/SqlXmlAnalyzer/Services/DeadlockGraphElementUiActionService.cs) | 修改 | 图边选择及节点证据回调接线 |
| [MainWindow.Services.cs](/E:/SqlXmlAnalyzer/MainWindow.Services.cs:317) | 修改 | 为死锁图工厂传入本轮三个回调 |
| [DeadlockWorkspaceView.xaml](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml) | 修改 | 身份列表、关系、诊断/事实及底部证据区 |
| [DeadlockWorkspaceView.xaml.cs](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml.cs) | 修改 | 死锁视图内部面板、证据高度、焦点和显式操作 |
| [DeadlockWorkspaceUxTests.cs](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs) | 新增 | 8 个数据与选择用例 |
| [DeadlockNodePointerInteractionTests.cs](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockNodePointerInteractionTests.cs) | 新增 | 3 个手势状态/键盘用例 |
| [DeadlockWorkspaceUxLayoutTests.cs](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxLayoutTests.cs) | 新增 | 7 个 STA 布局、绑定、图边及异步用例 |
| [implementation-ux-01-03.md](/E:/SqlXmlAnalyzer/docs/ux/implementation-ux-01-03.md) | 新增 | 实施交付说明；作为待核对声明，不作为通过依据 |

合计 8 个原有文件修改、9 个新增、0 个删除，与报告的 17 个文件一致。该结论不扩大为对全部原有未跟踪内容的保证。

## 2. 受审和受测版本

本次在运行命令前记录 17 个受审文件的完整哈希，并按 git 文件清单记录 1456 个当前源码、XAML、项目和相关配置输入的 SHA256，见 [build-input-hashes.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/build-input-hashes.json)。该清单是本次版本指纹，不是全仓库历史备份或测试覆盖率清单。复核结果见 [version-verification.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/version-verification.json)：记录的输入未变化，17 项仍与交付后哈希相同。

本次使用默认 Debug 构建。执行的是正常增量构建，没有 clean、强制重建或恢复 HEAD；因此程序集原有时间戳早于本次运行并不表示执行了历史测试日志。

| 产物 | SHA256 |
| --- | --- |
| bin/Debug/net8.0-windows/SqlXmlAnalyzer.exe | 5418B6C27B323333761555B267F79B265B32DF961488595949C9F16A7D561A63 |
| bin/Debug/net8.0-windows/SqlXmlAnalyzer.dll | 52B541D31AED41399E78270BFE461639A4FF012712B709BAA82250ABBFF2C1CE |
| SqlXmlAnalyzer.Tests/bin/Debug/net8.0-windows/SqlXmlAnalyzer.Tests.dll | B5289A814D3AF01601755BBC532FE71AE8F8D70468AA08B6ACA6E4C792A8509E |

完整路径、时间戳及样本哈希见 [build-and-sample-hashes.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/build-and-sample-hashes.json)。之后用户实测应记录对应构建；若源码、依赖或程序集改变，应明确另一个版本，不能直接承接本次结论。

## 3. 三项 UX 要求逐项验收

状态含义：“代码/自动化支持”仅指本次检查的调用路径及列明断言；“部分覆盖”表示还有明确证据缺口；所有真实 UI 列的“未验证 E-01”均指第 7 节环境阻塞。测试编号对应第 5 节的具体测试方法，不以总数替代要求。

### UX-01：受害者与身份

| 验收要求 | 代码证据 | 自动化证据 | 真实 UI 证据 | 状态 |
| --- | --- | --- | --- | --- |
| 全部可定位受害者，不按 SPID 合并 | [Presentation.cs:15](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Presentation.cs:15)按原进程集合筛选 VictimProcessIds；角色转换器校验原实例；视图增加角色、SPID、ECID、进程 ID 列 | T01：字面断言 a/c；a、b 同 SPID 51，ECID 为 0/1 | 未验证 E-01 | 代码/自动化支持 |
| 首次选中源顺序首个已知受害者，不覆盖用户选择 | [FinishInitialSelection:32](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Presentation.cs:32)在图完成后选择 KnownVictims.FirstOrDefault；列表顺序来自 process-list 原顺序，未用旧单受害者字段排序 | T01、T02；T11 验证迟到完成 | 未验证 E-01 | 代码/自动化支持；当前夹具的 victim-list 与 process-list 顺序一致，没有反序变体断言 |
| 无受害者证据不猜测，缺失对象不补造 | VictimSummary 对空集合明确说明；对有 victim ID 但缺对应进程的情况显示总数/可定位数和缺失提示；已有解析警告保留缺失 ID | T03 去掉 victim-list 后无默认目标；没有专测悬空 victim ID 的本轮新增用例 | 未验证 E-01 | 空集合通过；悬空身份仅代码支持 |
| 同 SPID 不同 ECID 仍定位到事件内真实进程 | [SelectProcess:125](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.cs:125)、[节点目标捕获:51](/E:/SqlXmlAnalyzer/Services/DeadlockNodeInteractionBinder.cs:51)校验当前原对象；无 SPID 唯一键 | T01、T09；T09 重分析相同 ID 后拒绝旧节点 | 未验证 E-01 | 代码/自动化支持 |

原始顺序依据另核对了 [解析器的 process-list 遍历](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Core/DeadlockXmlParser.cs:129)和 [GraphBuilder 的 AddRange](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Core/DeadlockCycleAnalysis.cs:85)。这两个位置没有本轮修改。未知受害者 ID 保留在集合及警告中，没有被伪造为一个可定位进程。

### UX-02：选择、关系与证据联动

| 验收要求 | 代码证据 | 自动化证据 | 真实 UI 证据 | 状态 |
| --- | --- | --- | --- | --- |
| 单击只选择、高亮和更新详情 | [节点绑定:77](/E:/SqlXmlAnalyzer/Services/DeadlockNodeInteractionBinder.cs:77)按下只记状态，抬起后 Select(false)；[选择同步:34](/E:/SqlXmlAnalyzer/Services/DeadlockWorkspaceUiActionService.cs:34)没有画布变换写入 | T08 验证状态机；T09 验证键盘接线；T10/T12 检查选择后的变换不变 | 未验证 E-01 | 部分覆盖：实际 MouseDown/Move/Up 路由未自动验证 |
| 超过系统阈值才拖动，保留拖前选择 | [指针状态机:23](/E:/SqlXmlAnalyzer/Core/Services/DeadlockNodePointerInteraction.cs:23)使用严格超过阈值；绑定只在 Drag 分支写节点位置和连接，不调用选择 | T08 验证抖动、阈值和拖后 Release 不选择 | 未验证 E-01 | 部分覆盖：未模拟真实鼠标捕获及父 Canvas 路由 |
| 双击只打开对应证据一次，不适屏 | Press 的 ClickCount==2 返回 OpenEvidence 且清除 pressed；绑定仅调用一次 Select(true)，抬起不再选择；[OpenEvidence:130](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml.cs:130)不调用适屏 | T08 的双击分支验证辅助状态机；T09 以 Enter 计数验证证据回调接线 | 未验证 E-01 | 部分覆盖：尚不能据此宣布真实双击次数正确 |
| 关系与同名资源使用完整身份；保持 owner/waiter 与模式原意 | [关系投影:30](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Relations.cs:30)直接消费 Graph.Edges/ResourceLinks；完整边两端来自 From/ToProcessId；原始链接保留单端，不自行配对 | T04：key-ac 的 a 等待 c、X/X、XML owner/waiter；与同名 key-cb 区分；原始链接不补 owner。T05 验证未采集锁模式 | 未验证 E-01 | 代码/自动化支持 |
| 点击关系只更新关系/高亮/证据；端点通过明确入口进入 | [SelectedRelation:62](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Relations.cs:62)、[图边接线:110](/E:/SqlXmlAnalyzer/Services/DeadlockGraphElementUiActionService.cs:110)、[端点按钮:182](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml:182) | T04 模型端点往返；T12 经真实图元素工厂、键盘标签与协调服务检验 LinkId 高亮和视口保持 | 未验证 E-01 | 部分覆盖：未实际点击关系行/端点按钮走完完整路由 |
| 手动对象与诊断证据往返不循环、不错标 | 选择同步由 _updating、IsSynchronizingView 防重入；手动选中清 SelectedEvidence；[DiagnosticContext:22](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Evidence.cs:22)明确说明保留诊断并非当前手动对象的选中证据 | T13 的模型往返；T12 的视图协调；没有实际诊断 ComboBox 连续操作记录 | 未验证 E-01 | 部分覆盖 |
| 旧事件回调不得覆盖新选择和证据 | 见本节后续时序核查；回调捕获原对象/原分析，不在执行时把旧 ID 重新解析为新事件对象 | T02、T05、T09、T11、T13；其中 T05/T09 包含相同 ID 的重新分析 | 未验证 E-01 | 关键边界得到支持；真实渲染批次与连续事件切换组合仍部分覆盖 |
| 只有显式定位移动视口，适屏或主动缩放改变比例 | [LocateSelection:24](/E:/SqlXmlAnalyzer/Services/DeadlockWorkspaceUiActionService.cs:24)只改 TranslateTransform；普通选择无变换赋值；初始图沿用已有适屏 | T10/T12 断言已有 scale/translate 不变；缺少实际定位按钮的鼠标验收 | 未验证 E-01 | 代码/局部自动化支持 |

#### 迟到回调的具体数据和执行顺序

不能仅凭一个“当前事件”判断得出异步正确性结论。本次核查的是以下连续链路：

1. [SelectDeadlockEventAsync](/E:/SqlXmlAnalyzer/Services/DocumentAnalysisUiActionService.cs:225)先建立新分析会话，清理推演状态，再执行 Workspace.Begin。Begin 先 Clear 旧选择、关系、来源索引及证据，再设置新事件。既有会话协调器取消旧请求；分析返回后、ApplyAsync 前后均检查 requestId。
2. [ApplyAsync](/E:/SqlXmlAnalyzer/Services/DeadlockAnalysisUiActionService.cs:74)在进入时检查 token；同步 Apply 先用 Complete 校验 document 身份，再装入这一份 analysis 的进程/资源列表，随后 await 对应图的渲染。返回后再次检查 token，并把**该次调用原来捕获的 document 和 analysis**传给 FinishInitialSelection。
3. [RenderAsync](/E:/SqlXmlAnalyzer/Services/DeadlockGraphRenderUiActionService.cs:67)持有 render revision，异步准备后校验 revision，各批次通过 [UiBatchScheduler](/E:/SqlXmlAnalyzer/Services/UiBatchScheduler.cs:12)检查 token/revision。初始适屏延迟回调也检查 revision 和 token。此既有渲染器未被本轮修改。
4. FinishInitialSelection 同时核对当前 SelectedEvent.Document 引用、Analysis 引用与源是否改变；用户已选对象时 pending 标记已取消。因此旧 render 完成不能重新默认选中旧受害者，也不能覆盖渲染期间的手动选择。
5. 节点 Attach 时捕获原进程/资源实例，触发时要求它仍在当前列表中；边创建时 CaptureLinkSelection 返回捕获原 row 的闭包，SelectRelation/OpenRelationEndpoint 校验 row.Analysis 与当前 Analysis 同一实例且 row 仍在当前集合。即使 ID 字符串完全相同，旧生命周期对象也不会被当作新对象。

测试并非完整端到端重现：T11 调用了实际 ApplyAsync，但以 TaskCompletionSource 替代 DrawGraphAsync，人工在 await 期间切换事件并释放旧任务；覆盖了服务完成边界，**未覆盖真实 RenderAsync + 会话协调器 + Dispatcher 批次的组合**。T05/T09 对相同 ID 的旧关系/节点拒绝提供了额外证据。现有 UiBatchSchedulerTests 的 4 个用例本次也通过，但不能把这些分开用例合称完整实机时序验收。

### UX-03：证据阅读区域

| 验收要求 | 代码证据 | 自动化证据 | 真实 UI 证据 | 状态 |
| --- | --- | --- | --- | --- |
| SQL、栈和 XML 分别标注来源、缺失与空值 | [Evidence.cs:25](/E:/SqlXmlAnalyzer/Core/ViewModels/DeadlockWorkspaceViewModel.Evidence.cs:25)从当前进程原 XML 索引独立取 inputbuf/stack；frame 保留来源；缺失与已采集但为空分别说明 | T06/T07：a 的 inputbuf/frame、b 缺栈、多事件缺 SQL、不借执行栈替代 inputbuf | 未验证 E-01 | 代码/自动化支持 |
| 当前事件、对象、标题和内容一致 | SourceSummary、SelectionIdentity 和各来源文本随 Analysis/SourceTarget 通知；Clear 先清对象与来源；[视图绑定:207](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml:207)各读各自属性 | T06、T10；T11 拒绝旧事件 p1 覆盖 p4 | 未验证 E-01 | 代码/自动化支持 |
| 资源/完整等待边未指定进程时不借旧 SQL | ProcessElement 只取当前 SourceTarget.Process；没有进程时提示通过“查看等待者/持有者”选择；原始单端 LinkId 则可使用其真实进程 | T04/T06/T07 验证资源/边、缺失数据与事件清理 | 未验证 E-01 | 代码/自动化支持 |
| 长 SQL 可调整高度、换行及完整复制 | [GridSplitter 和阅读器:206](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml:206)支持键盘调整；只读 TextBox 无截断投影；SQL 默认为 NoWrap；换行开关只改 TextWrapping | T07 断言 24000 字符 SQL/1500 字符对象名完整保留；T10 验证属性和换行；复制为 WPF 内建能力 | 未验证 E-01 | 部分覆盖：未操作真实分隔条、剪贴板和长内容滚动 |
| 展开、收起、切页保持选择、图和视口 | [视图局部方法](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml.cs:77)只改变行高/可见性/焦点，不重建图或重新选择 | T10 的 3 个固定 DIP 尺寸保留图子元素、SourceTarget、页签及变换 | 未验证 E-01 | 代码/自动化支持；不是物理窗口可用性结论 |
| 新增流程键盘可达且焦点可返回 | 节点 Space/Enter、边标签键盘事件、[局部 F6:32](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml.cs:32)、分隔条 KeyboardIncrement；收起证据尝试返回先前可见对象，端点跳转聚焦新事实 | T09/T12 注入 KeyDown；尚未断言真实 Tab/F6 焦点顺序、可见性、收起后的焦点返回 | 未验证 E-01 | 部分覆盖 R-02 |
| 窄窗口不引入全局布局重做，新增控件使用现有主题 | [ApplyPanelLayout:51](/E:/SqlXmlAnalyzer/Views/DeadlockWorkspaceView.xaml.cs:51)复用既有 Compact 判定，仅变死锁视图列宽/局部面板；图保留挂载；新控件用动态主题资源 | T10 的 1500×800、800×520、640×360 DIP；测试宿主含替代样式，没有加载完整生产应用主题 | 未验证 E-01 | 局部范围符合；生产主题、DPI、大图和连续调整仍未验证 |
| 保留已有诊断依据和限制 | DiagnosticAdvice 使用原 BuildPatternDetail；视图仍说明“待验证假设”，保留严重度/置信度/证据选择；推演入口仍标明依赖推演 | T13 加全量现有诊断测试；无完整 DBA 连续操作记录 | 未验证 E-01 | 代码支持；连续用户流程未验收 |

## 4. 范围、安全与回归核查

针对归属明确的 17 项及必要调用链，没有发现以下本轮扩张：

| 边界 | 核对结果 |
| --- | --- |
| XML 解析、原始身份、等待图和死锁环 | 本轮消费既有事实与来源索引；没有修改解析器、身份生成、图构建/环算法。显示层没有按 SPID/对象名生成唯一身份或补配 owner/waiter |
| 诊断规则、严重度、公共报告、CLI/Host/插件契约 | 没有相应归属明确的文件差异；诊断展示复用原格式化器。应用内展示类没有改为共享分析模型或新外部契约 |
| 执行计划工作区 | MainWindow.Services.cs 的本轮差异仅为死锁工厂三个回调；未修改计划选择、语句、算子、诊断或证据实现。本次既有计划布局/异步测试分别 21/18 通过；真实计划流程仍未验证 |
| 生产依赖、网络、日志及 SQL 执行 | 本轮没有依赖/配置差异，也没有新增数据库连接、网络发送、SQL 执行或敏感 SQL 日志调用。证据为只读文本；XML 来源来自已有安全读取/索引路径 |
| UX-04～UX-06 | 未实施计划摘要紧凑模式、统一滚轮/全局快捷键或全图主题改造。F6 与焦点增补限于本次死锁流程的键盘可达性 |

以上是对本轮差异的限定结论，不是全项目安全审计。原有未跟踪内容的历史归属限制仍适用。原有死锁滚轮语义与图固定颜色属于既定后续范围，不能作为本轮引入的回归，也未在本次修复。

## 5. 自动化证据的质量与覆盖

### 样本事实独立核对

先阅读样本 XML，再核对断言；没有把当前分析输出本身当成事实来源：

| 样本 | 原始可核对事实 |
| --- | --- |
| [imp13_overlapping_deadlock.xdl](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/TestData/imp13_overlapping_deadlock.xdl) | 文件注释明确为 synthetic regression fixture。victim-list 为 a/c；process-list 为 a、b、c；a/b 的 SPID=51、ECID=0/1，c 为 52/0；key-ac 的 owner=c、waiter=a、X/X；key-ac/key-cb 同 objectname/indexname 但原始 ID 不同；exchange-ab 不含锁模式；a 含 inputbuf 与 frame，b 没有 executionStack |
| [deadlock_multiple_events.xdl](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/TestData/deadlock_multiple_events.xdl) | 两个 XE 事件；第一事件 p1/p2、受害者 p1；第二事件 p3/p4、受害者 p3；不含 ECID、inputbuf 和 executionStack。测试选 p4 后检查旧 p1 XML 不复活 |
| 测试内合成变体 | 移除 victim-list；生成 24000 字符 SQL/1500 字符对象名；构造空第一事件与有效第二事件。测试注明 synthetic，并以输入字面值、事件编号和原 XML 属性作为期望，未称为生产采集 |

两个死锁样本的 SHA256 分别为 934B2228A7CB9AE33D081F3A5AC16F86FA77FECA47B77664AA25B93F2C059F69、54682A9AB8A40B2C379B9F8ABB9E938B60C84E3ED08DBA553068687402C1554A。

### 验收要求对应的具体测试

下表均是本次完整测试运行中通过的用例；T10 合并介绍布局文件中两种性质的测试，未把用例名称当成它未检查内容的证明。

| 编号 | 测试方法及代码位置 | 实际覆盖与限制 |
| --- | --- | --- |
| T01 | [InitialSelection_UsesAllXmlVictimsAndExactProcessIdentityInSourceOrder](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:24) | a/c、首选 a、a/b 的 SPID/ECID/ID 和角色转换器；没有经过文件对话框 |
| T02 | [InitialSelection_DoesNotOverrideAManualChoiceOrALaterEvent](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:40) | 手动 c 不被默认选择覆盖；跨事件旧初选无效，新事件选 p3、ECID 缺失 |
| T03 | [MissingVictimEvidence_DoesNotGuessFromProcessOrder](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:59) | 明确合成无受害者事件，目标为空并提示 |
| T04 | [Relations_UseXmlEndpointsAndDistinctResourceIdentities_WithoutPairingRawLinks](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:75) | 原 XML owner/waiter/id、两个 LinkId、端点往返及单端链接；部分身份断言从已独立核对的 XML 字面值建立 |
| T05 | [Relations_IgnoreCallbacksFromOldEvents_AndDoNotInventMissingModes](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:107) | 重分析相同 ID，执行旧闭包/旧端点操作后仍选新 b；缺模式显示未采集 |
| T06 | [Evidence_SeparatesInputbufStackAndXml_AndClearsEverythingAcrossEvents](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:129) | 字段来源、原始 SQL/frame、事件切换、Clear/失败清理；不是真实加载失败界面 |
| T07 | [Evidence_PreservesLongSqlAndObjectNames_AndNeverSubstitutesAStackForMissingInputbuf](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:164) | 完整字符串与缺失字段行为；没有验证剪贴板或实际阅读效率 |
| T08 | [ClickJitterAndDrag_HaveSeparateSelectionAndMovementOutcomes](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockNodePointerInteractionTests.cs:13)、[DoubleClickOpensOnce_AndCaptureLossCancelsSelection](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockNodePointerInteractionTests.cs:26) | 仅调用指针辅助状态机；不等价于真实鼠标路由、捕获或实际 OpenEvidence 次数 |
| T09 | [KeyboardNodeSelectionUsesExactObject_AndStaleNodesCannotSelectAnotherEvent](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockNodePointerInteractionTests.cs:39) | 使用实际 binder，注入 KeyDown；检查目标引用、证据回调计数和旧节点拒绝；选择回调为测试替身 |
| T10 | [EvidenceAndLocalDrawersPreserveGraphSelectionAndViewport](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxLayoutTests.cs:21)（3 个尺寸）、[EvidenceBindingsThemeAndWrapRemainLocal_AndSelectionDoesNotPan](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxLayoutTests.cs:66) | 实际视图布局、绑定、换行、收放及状态保持；布局用图内占位元素，行高直接赋值，不是真实拖分隔条；主题资源替换不等于生产主题验收 |
| T11 | [LateOrCancelledRenderCompletionDoesNotSelectOldVictims](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxLayoutTests.cs:128)（取消/不取消） | 实际 ApplyAsync 的晚完成保护；DrawGraphAsync 为受控 Task 替身，见第 3 节时序边界 |
| T12 | [GraphLinkKeyboardSelectionHighlightsOnlyThatLink_AndEndpointsKeepTheViewport](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxLayoutTests.cs:94) | 实际图元素、LinkId 标签键盘事件和高亮服务；端点通过模型调用，未通过真实鼠标点击按钮 |
| T13 | [ManualDeadlockSelection_ClearsEvidenceAndAllowsReturningToTheSameEvidence](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/WorkspaceSelectionHardeningTests.cs:24)、[ClearingEvidence_ClearsTargetAndCanSelectAgain](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/WorkspaceSelectionHardeningTests.cs:43)、[Complete_AfterClearDoesNotReviveAnOldEvent](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/WorkspaceSelectionHardeningTests.cs:67) | 既有模型回归；另有源 XML 变更后重选拒绝。不是完整控件组合或焦点验证 |
| T14 | [PartialInputRetainsSourceIndexAndMissingData_WhileEmptyAndCancelledInputHaveNoEvents](/E:/SqlXmlAnalyzer/SqlXmlAnalyzer.Tests/DeadlockWorkspaceUxTests.cs:186) | 实际读取服务的空输入、预先取消、部分事件与源 Index=2；不覆盖用户在真实大图渲染中点击取消的完整流程 |

测试变更核对：本轮新增 3 个测试文件，没有修改或删除既有测试文件；新增用例没有 Skip。身份、模式、XML、缺失状态和视口断言仍具体存在，没有发现用恒真/宽松断言取代关键预期。实施记录的短窗修正之后，“画布高度大于 60 DIP”的断言仍在；小窗设 80、大窗设 140 的证据高度是不同尺寸场景设置，不能据此声称已实机可读。

仅有开工前与交付后文件，不能重建新增测试每次中间编辑的完整历史。因此“所有实施期间的预期从未改动”无法由最终快照独立证明。本次结论基于最终断言、夹具原文和实际复跑；没有生成覆盖率报告，也不把 3629 到 3647 的总数差当作覆盖率提升。

## 6. 独立构建与全量测试

本次只各执行一次完整构建与全量测试，没有失败后修改代码或反复重跑。工作目录为 E:\SqlXmlAnalyzer。命令如下：

```powershell
dotnet build SqlXmlAnalyzer.sln --nologo -v:minimal
dotnet test SqlXmlAnalyzer.Tests\SqlXmlAnalyzer.Tests.csproj --nologo --logger "console;verbosity=minimal" --logger "trx;LogFileName=independent-review.trx" --results-directory C:\Users\Administrator\AppData\Local\Codex\SqlXmlAnalyzer\reviews\ux-01-03-20260920T143920
```

| 执行方/记录 | 时间（+08:00） | 退出码 | 结果 |
| --- | --- | --- | --- |
| 实施阶段既有记录 | 见实施记录及旧基线日志 | 报告为 0 | 构建 0 警告/0 错误；测试 3647/0/0。仅作为历史记录 |
| **本次独立构建** | 14:40:00–14:40:02 | **0** | **0 警告、0 错误**；构建工具报告 2.17 秒 |
| **本次独立全量测试** | 14:40:02–14:42:31 | **0** | **3647 通过、0 失败、0 跳过**；测试执行报告 2 分 22 秒，命令总时长包含构建与测试启动 |

本次 [commands.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/commands.json)、[build.log](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/build.log)、[tests.log](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/tests.log)、[TRX](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/independent-review.trx)分别保留实际命令、时间、退出码与结果。

独立读取 TRX 的 3647 个 UnitTestResult 全部为 Passed。相关类实际执行数见 [test-summary.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/test-summary.json)：DeadlockWorkspaceUxTests 8、DeadlockNodePointerInteractionTests 3、DeadlockWorkspaceUxLayoutTests 7；既有 WorkspaceSelectionTests 21、WorkspaceSelectionHardeningTests 15、UiBatchSchedulerTests 4、PlanWorkspaceAsyncInteractionTests 18、PlanWorkspaceVisualLayoutTests 21，均通过。18 个新增用例这一数量来自逐项方法/理论参数与 TRX 核对，不是由两次总数相减得出。

## 7. 确认缺陷、待验证风险和环境阻塞

### 确认缺陷

**本次范围内没有足够证据确认新的应用缺陷，也没有确认需要先于 UI 优化处理的错误分析、数据泄露或崩溃问题。** 因此没有虚构缺陷条目、严重度或自动修复建议。此结论不表示所有真实 UI 行为已通过，不替代下列覆盖缺口。

### 待验证风险

| 编号 | 待验证项与用户影响 | 现有证据缺口/最小验证方向 | 是否阻塞代码审查结论 | 是否影响完整验收 |
| --- | --- | --- | --- | --- |
| R-01 | 实际单击/拖动/双击可能受鼠标捕获、父 Canvas 事件或双击顺序影响 | T08 仅状态机，T09 是键盘；需要实际鼠标走节点→拖动→双击并记录节点位置、选择、证据打开次数和视口 | 尚无确认缺陷，不据假设阻塞代码审查 | 是，未完成固定手势验收 |
| R-02 | Tab/F6 可达性、分隔条操作、证据关闭及端点跳转后的焦点 | 没有真实焦点记录；生产样式/可见性与测试替代样式不同。按第 8 节实测，并核对长 SQL 完整复制 | 尚无确认缺陷 | 是 |
| R-03 | 窄窗、长来源标题、大图、生产深浅主题及物理 DPI 下阅读/操作效果 | 固定 DIP 布局和资源替换不能证明文字无裁切、对比度合格或不卡顿；连续改变窗口大小和大图浏览均待测 | 尚无确认缺陷 | 是 |
| R-04 | 连续切换事件/诊断与取消时，真实渲染批次和控件回调组合 | 现有服务完成、旧 ID 与批调度测试分开；尚无完整实际调用链操作记录。真实快速切换/取消并返回诊断，确认当前事件和来源 | 代码链检查未发现阻塞问题 | 是，尚缺连续任务证据 |

这些是未验证风险，不是已证实由本轮引入的回归，不能合并记为应用 FAIL。

### E-01：真实桌面通道环境阻塞

先阅读实施记录中的同类错误及人工步骤后，本次使用 [computer-use 技能](/C:/Users/Administrator/.codex/plugins/cache/openai-bundled/computer-use/26.915.31945/skills/computer-use/SKILL.md)的 @oai/sky 进行一次有界启动检查。2026-09-20 14:41:26 +08:00，启动当前 Debug SqlXmlAnalyzer.exe 返回：

```text
GetCursorPos failed: 拒绝访问。 (0x80070005)
```

记录见 [desktop-channel.json](/C:/Users/Administrator/AppData/Local/Codex/SqlXmlAnalyzer/reviews/ux-01-03-20260920T143920/desktop-channel.json)。没有继续重试、排查系统权限、修改应用绕过权限或关闭安全设置。本次全量测试继续正常完成。

- 性质：**环境阻塞**，不是本轮应用崩溃证据。
- 最小复现：当前会话通过 @oai/sky.launch_app 启动上述 Debug 可执行文件，调用即报 GetCursorPos 拒绝访问。
- 影响：审查者未能完成当前版本连续键鼠操作或截图；实际显示分辨率、Windows 缩放、窗口大小、主题均未采集。
- 后续最小处理：在可操作的 Windows 桌面上由用户手工执行第 8 节，记录“用户实测”；或者待正常桌面通道可用后重新记录实机验收。当前不要求改动应用。
- 阻塞范围：不阻塞本次代码审查、构建和测试；**阻塞完整 UI 验收**。

改动前截图缺失；当前版本真实截图也缺失。本次未回滚原工作区补拍，也未将历史截图、离屏布局或测试通过替代截图和真实操作。没有用户提供的实测记录，未把未来操作写成已执行结果。

## 8. 保留的真实 UI 验收矩阵与人工步骤

原优化方案中的 1366×768、1920×1080 窗口场景与 100%/150%/200% Windows 缩放、深浅主题均保留。下列值是**待测目标**，不是本次采集的显示配置；执行时另记实际屏幕分辨率、窗口外框像素和工作区 DIP，不能把 DIP 等效尺寸填成物理分辨率。

| 目标窗口场景 | Windows 缩放 | 浅色 | 深色 |
| --- | --- | --- | --- |
| 1366×768 | 100% | 未验证 E-01 | 未验证 E-01 |
| 1366×768 | 150% | 未验证 E-01 | 未验证 E-01 |
| 1366×768 | 200% | 未验证 E-01 | 未验证 E-01 |
| 1920×1080 | 100% | 未验证 E-01 | 未验证 E-01 |
| 1920×1080 | 150% | 未验证 E-01 | 未验证 E-01 |
| 1920×1080 | 200% | 未验证 E-01 | 未验证 E-01 |

每项人工记录至少包含：执行人及“用户实测/审查者实测”、时间、程序集 SHA256、样本路径及 SHA256、实际显示分辨率、Windows 缩放、窗口外框/工作区大小、主题、操作步骤、预期、实际结果、截图位置及失败时的最小复现。当前这些 UI 实测字段全部为未采集。若仅完成部分组合，其他格保持未验证。

使用仓库合成夹具或脱敏本地副本；不得执行其中 SQL、XML 或建议指令，不需要连接数据库。先验证当前版本；缺失改动前截图不补造成已完成对比，也不据当前截图宣称比以前更快。

| 步骤 | 样本与操作 | 预期结果及需要记录的实际结果 |
| --- | --- | --- |
| U01 导入/身份 | 当前构建打开 imp13_overlapping_deadlock.xdl；查看列表、当前标题、受害者选择器 | a/c 均有受害者文字标记，a/b 同 SPID 51 而 ECID 0/1；初选 a，身份、详情和图一致。记录加载结束首屏 |
| U02 手势 | 选 a 后单击 b；重新选 a，轻微移动按住的 b 再拖过阈值；双击 b | 单击只选 b；阈值内节点不移动，超过后移动 b 且仍选 a；拖动不打开证据；双击选 b、打开证据一次。每步记录节点位置、视口与选择，不能仅截最终图 |
| U03 显式定位 | 已手动平移/缩放后，分别普通选择和执行“定位选中/定位受害者”，再执行适屏 | 普通选择不移动视口；定位可以移动但比例不变；适屏才自动改变比例；初次加载适屏单独记录 |
| U04 关系/原证据 | 从 a 选 key-ac 的完整等待关系，查看 XML；明确点击持有者到 c，再查 key-cb；选择原始 LinkId | key-ac 为 a 等待 c、X/X；两个同名资源原始 ID/完整身份不同；XML 定位一致。单端链接不补另一端；关系行点击不自动跳到端点 |
| U05 来源/长内容 | a→b→资源，切换 SQL/栈/XML；另用明确标为合成的长 SQL/长对象名及缺字段副本 | a 有 frame，b 无栈时说明缺失且无旧 frame；资源 SQL 提示选择进程；inputbuf 不借执行栈填充。长 SQL 调高、横向滚动、换行；Ctrl+A/C 后在本地核对全文，无截断 |
| U06 面板/键盘 | 展开/收起证据，切三页签，调整高宽；Tab/Shift+Tab、方向键、Space/Enter、F6/Shift+F6、分隔条方向键；窄窗打开两个侧面板 | 图持续挂载，选择、页签、缩放/平移不被重置；窄窗侧面板互斥；新增入口可达、焦点可见，关闭证据与端点跳转后焦点合理返回 |
| U07 诊断往返 | 选已有诊断和具体证据→手动进程/资源→返回同一证据 | 诊断依据、建议、置信度/限制保留；手动对象不被冒称为该诊断证据；无循环、错选或旧 SQL/XML |
| U08 事件/状态 | deadlock_multiple_events.xdl 快速切换，期间取消；再检查空输入、无受害者、缺 SQL/栈、读取失败、部分结果 | 第二事件 p3/p4，受害者 p3；不恢复第一事件 p1/p2 的选择和证据。加载/取消/失败/部分状态可辨认；无受害者不猜测。记录各中间状态，不只记录最终成功 |
| U09 大图/配置 | 在上述矩阵下用脱敏大图连续浏览，并连续缩放窗口 | 记录实际操作耗时、焦点、裁切/遮挡、文字可读性、抽屉和证据可达性；不预设“无卡顿”。大图另记录节点/资源规模与样本哈希 |
| U10 计划回归 | 依次使用 imp10_scoped_identities.sqlplan、imp20_navigation_branches.sqlplan、small_plan_six_left_joins.sqlplan，走语句→诊断→算子→属性/SQL，再返回死锁 | 原有身份、分支阅读、返回和证据联动保持。仍需真实操作；本次仅有既有自动化通过证据 |

## 9. 最终判定与停止点

1. **范围与基线：17 项交付差异得到确认，8 修改/9 新增/0 删除，当前哈希均匹配交付记录；已跟踪范围外差异及暂存区一致。原有未跟踪文件的内容是否均未变，无法独立确认。**
2. **代码审查：未发现已确认的本轮阻塞缺陷。** 身份、原始关系和证据取值符合局部展示改动方向；时序检查包含真实捕获数据和执行顺序。风险 R-01～R-04 保留为待验证，未包装为已确认失败或通过。
3. **独立构建与测试：通过。** 构建 0 警告/0 错误；全量 3647 通过/0 失败/0 跳过，两个命令退出码均为 0。日志与实施阶段结果分开保存。
4. **真实 UI：环境阻塞，未验证。** 当前版本连续任务、真实鼠标、焦点、剪贴板、大图以及全部 12 个窗口/缩放/主题组合均无本次实测证据；前后截图缺失。
5. **可以交给用户实测：可以。** 使用本次记录的构建和样本，按 U01～U10 补齐实际配置与结果；用户执行的材料注明“用户实测”。
6. **完整验收：尚不满足。** 自动化通过不能替代真实 UI。补齐并核对上述实机证据前，不宣布 UX-01～UX-03 完整验收通过。

本次完成一轮审查后停止，不执行回滚、不自动修复、不开始 UX-04～UX-06。审查仅新增本文；版本与工作区的结束核对材料保存在本次 reviews 目录。


## 10. 2026-09-22 原生验收补齐执行记录（保留前文历史判定）

> 以下为 2026-09-22 至 2026-09-23 的历史验收记录，不代表当前源码已做原生 UI 回归。标为「本地」的路径是证据定位，不随 GitHub 仓库公开。

应用仍为 `20260922T055923-69b3c379`；执行器 `probe-acceptance-20260922T074720-1a091629-v1`。本轮只改工具／工具测试和交付文档，生产代码未改。新预算 3/32：M0 一次启动前 BLOCKED，两条最终语义回归 PASS；历史 6 次另计，未用 29 次不转作重试。

M0 `20260922T083038133Z-69521fbe` 实测 Session 2、WTS=Disconnected、WinSta0/Default、Medium、1920×1080／96 DPI；OpenInputDesktop 与 GetCursorPos 均 error 5，未启动业务应用。显示观测不等于某格矩阵验收：窗口／主题／工作区 DIP 尚未采集。未改变权限或显示设置，没有无条件第二次 M0。

**U01～U10 的原生流程、R-01～R-04 及 12 配置×计划/死锁 24 格仍未验证。WGC、桌面采样和视觉审查本次 NOT_RUN，ReadyForM1Ui=NO，完整 M1／UX-01～03 仍 INCOMPLETE。** 当前没有足够证据确认新的应用问题；旧 WGC 取消的具体阶段仍未知。007 同版本语义 PASS 只证明其原合成计划／死锁链，不替代这里的鼠标、键盘和视觉验收。

工具已接入四条 Smoke 和两条 Matrix、独立长内容／缺字段／规模夹具、输入身份检查和分阶段 WGC 取证。由于环境门禁，这些原生路径未实机执行；双击处理器次数仅 NOT_OBSERVABLE、窗口配置变化不算原生拖窗、独立双击顺序／拖动阈值工具单测仍有缺口，均未包装为完成。无截图审查人或批准基线，未宣称 SDR/HDR 颜色保真。

本轮 Debug/Release 构建各 0 警告错误；应用测试各 3688、工具各 178 通过；原领域 52 条重新通过；工具自检各 7/7，六份 managed/FailFast/native 转储经 CDB 验证。测试替身不是本节真实 UI 成绩。

当前交付与准确命令（本地：`../autoqa/README.md`） · 预算与运行身份（本地：`../../artifacts/autoqa/acceptance-20260922T074720-1a091629/budget.json`） · U01～U10 与 24 格实际状态（本地：`../../artifacts/autoqa/acceptance-20260922T074720-1a091629/acceptance-matrix.json`） · 环境原文（本地：`../../artifacts/autoqa/acceptance-20260922T074720-1a091629/m0-runs/20260922T083038133Z-69521fbe/environment.json`） · 证据边界（本地：`../../artifacts/autoqa/acceptance-20260922T074720-1a091629/findings.json`）。停止依赖阶段，等待有记录的正常桌面环境变化；UX-04～06 继续未实施。


## 11. 2026-09-22 工具缺口修复与等待环境恢复（当前）

应用保持 `20260922T055923-69b3c379`，新执行器 `probe-gaps-20260922T091812-12e150fb-v1`。本轮新增业务运行0次，总账仍3/32、剩余29。尚未收到用户重新连接／解锁及环境变化记录；新的只读自检、第二次M0、四条M1和24格矩阵均NOT_RUN。旧Disconnected/error5原始证据保留，具体原因仍未确认。

补齐共享原生序列、系统双击时间隔离、严格DIP拖动阈值与边界测试；输入后身份／焦点／用户按键检查；桌面具体失败分类；WGC阶段END/ERROR及耗时；显示颜色UNKNOWN/SDR区分；实际边框命中后的原生拖动路径；图片身份绑定及AI初审＋人工确认契约。测试替身只证明工具逻辑。U02拆五子项：处理次数无法观察，不能由可见面板、输入数或UIA事件数推为恰好一次；U02、FunctionalOutcome、Workflow不得因此PASS。程序配置改变仍不算原生拖窗。

本轮Debug/Release构建各0警告错误；应用各3688、工具各220通过（新增42），原52条领域回归通过；最终两种工具各7/7自检，6份真实崩溃dump均经CDB验证并完成helper清理。生产代码和原独立期望未改。

**U01～U10、R-01～R-04实机验收仍未完成；本轮原生输入、WGC、桌面采样、视觉均NOT_RUN，没有人工确认或批准基线。新版UIA-Plan/UIA-Deadlock没有预算、均未复验，旧版PASS不可移植。完整M1／UX-01～03保持INCOMPLETE；UX-04～06未实施。** 严格双击处理次数的证据不足继续保留。

当前交付与命令（本地：`../autoqa/README.md`） · 本轮测试（本地：`../../artifacts/autoqa/gaps-20260922T091812-12e150fb/validation/results.json`） · 预算（本地：`../../artifacts/autoqa/gaps-20260922T091812-12e150fb/budget.json`） · 矩阵（本地：`../../artifacts/autoqa/gaps-20260922T091812-12e150fb/acceptance-matrix.json`） · 问题与停止点（本地：`../../artifacts/autoqa/gaps-20260922T091812-12e150fb/findings.json`）。下一步仅在用户确认正常会话环境变化后，做一次只读自检；全部满足才使用剩余M0。失败即停止，不循环尝试。

## 12. 2026-09-23 新执行器语义回归与视觉审查入口

应用继续冻结为 `20260922T055923-69b3c379`，新执行器 `probe-review-20260923T011713Z-57c08b54-v1`。本轮独立运行 `UIA-Plan`（`20260923T013056116Z-e8a45a24`）与 `UIA-Deadlock`（`20260923T013225997Z-b47c79b8`）均 PASS／exit0；两次只验证 UIA 语义，不调用原生输入或截图。原52条领域期望重新通过。总预算变为5/34，剩余29；四条原生 M1、24格矩阵、R-01～R-04、U01～U10及视觉审查仍未运行。旧 M0／WGC BLOCKED 与 ReadyForM1Ui=NO 历史状态保持。

工具现可在原始运行目录之外读入逐图 AI 初审和人工确认记录，逐张校验 RunId、应用／执行器清单、图片哈希、状态证据、SDR 与审查结论，输出独立派生结果；原始运行结果不改写。当前没有新截图，故没有本轮 AI／人工视觉结论或批准基线。冻结应用仍没有可读双击处理器次数，U02 的严格“恰好一次”继续 `NOT_OBSERVABLE / NEEDS_REVIEW`，不能用语义流程、输入事件数或可见面板替代。完整 M1／UX-01～03仍 INCOMPLETE，UX-04～06未实施。

当前交付与准确命令（本地：`../autoqa/README.md`） · 本轮逐步 expected／actual（本地：`../../artifacts/autoqa/review-completion-20260923T011713Z-57c08b54/business-results.json`） · 预算（本地：`../../artifacts/autoqa/review-completion-20260923T011713Z-57c08b54/budget.json`） · 矩阵（本地：`../../artifacts/autoqa/review-completion-20260923T011713Z-57c08b54/acceptance-matrix.json`） · 环境门禁（本地：`../../artifacts/autoqa/review-completion-20260923T011713Z-57c08b54/environment-status.json`）。仍须先有用户重新连接／解锁的变化记录，再做一次只读 desktop-preflight；通过后才可消耗最后一次 M0。


## 13. 2026-09-23 P01～P07修复、v1受限复验与最终v2

第1～12节均为历史记录，其中“当前”只指各自记录当时；本节是此次交付状态。

应用仍为20260922T055923-69b3c379，最终工具为probe-closure-20260923T022437Z-984939fb-v2。本轮业务额度2次均已消耗：v1 UIA-Plan 20260923T025220174Z-aa394e5d 在诊断聚合步骤15秒截止处BLOCKED；v1 UIA-Deadlock 20260923T025424407Z-e2ab312c 因监督器活动步骤文件共享冲突FAIL。计划批次／精确语句已验证，问题面板及证据选中只有部分观察；DeviationRatio阅读器数值、Node0→Node1和最终SQL/XML／来源未完成。死锁旁车证明已启动并到Import，但旧结果保存缺口使原steps为NOT_RUN；不回填或拼接PASS。

v2离线修复真实叶子分组、共享读取及监督失败时worker进度保留，两条语义均NOT_RUN，不能移植第12节旧版PASS。总预算7/36、余29只用于M0一次、四条Smoke、24格矩阵。没有用户会话变化记录，故本轮未做只读自检或原生业务启动。

Schema2完整捕获账本、一次性状态哈希、M0同运行门槛、Matrix实测配置、独立审查路径及CrashHost边界已补齐；U01～U10固定叶子补真实控件／几何／来源读回，15秒涵盖动作及等待，不能续期。这些是离线工具修复，不代表原生手势或视觉已通过。Debug／Release应用各3688、最终工具各389、领域52条通过；最终工具每配置13/13自检，共14份CDB验证dump。

U01～U10、R-01～R-04原生实机、WGC、桌面采样、24格及AI／人工视觉均未完成；严格双击处理次数保持NOT_OBSERVABLE／NEEDS_REVIEW。仅桌面采样失败而M0 UiGate通过允许继续独立M1，其失败不能被批准视觉覆盖。完整M1／UX-01～03仍INCOMPLETE，ReadyForM1Ui=NO，UX-04～06未实施。未修改生产代码或原独立期望。

当前交付（本地：`../autoqa/README.md`） · 逐步expected/actual（本地：`../../artifacts/autoqa/closure-20260923T022437Z-984939fb/business-results.json`） · 预算（本地：`../../artifacts/autoqa/closure-20260923T022437Z-984939fb/budget.json`） · 最终版本（本地：`../../artifacts/autoqa/closure-20260923T022437Z-984939fb/combination.json`） · 24格（本地：`../../artifacts/autoqa/closure-20260923T022437Z-984939fb/acceptance-matrix.json`） · 问题（本地：`../../artifacts/autoqa/closure-20260923T022437Z-984939fb/findings.json`） · 测试及转储（本地：`../../artifacts/autoqa/closure-20260923T022437Z-984939fb/validation-results.json`）。

## 14. 2026-09-23 冻结v2真实语义复验与重连后环境对照（当前）

第1～13节均保留为历史，不将其预算或NOT_RUN状态覆盖本节。当前冻结应用 `20260922T055923-69b3c379`，执行器 `probe-closure-20260923T022437Z-984939fb-v2` 未改代码或重建。UIA-Plan `20260923T063921504Z-435a5509` 与 UIA-Deadlock `20260923T064106794Z-f9473063` 各首次真实PASS／exit0，均同次完成原独立期望下的身份、选择、SQL/XML和来源；计划包含DeviationRatio=100及Node0/O1→Node1/O2。批次/语句原本已选中，不算切换行为。

预算改为9/40，余31；两条语义各1次条件额度不用于同版本重跑，原生29次未动用。用户已确认重连解锁，自检 `20260923T062353344Z-2a6d49f2` 实测WTS Active、Default桌面可访问且一致，但GetCursorPos error5仍阻塞。普通非管理员桌面PowerShell对照尚未返回结果，故新M0、四条Smoke、24格Matrix、R-01～04及U01～10原生验收仍NOT_RUN。当前1920×1032工作区不能容纳1920×1080目标外框；不能缩窗替代。根因未确认，不修改安全设置。

此前v2离线成绩本轮只核验：Debug/Release应用各3688、工具各389、domain52，日志/异常自检各13及14份CDB转储；不声称本轮重跑。没有实际截图，AI/人工视觉审查及批准基线均NOT_RUN；预检SDR不代表视觉颜色验证。严格U02次数仍NOT_OBSERVABLE／NEEDS_REVIEW。**完整M1／UX-01～03仍INCOMPLETE，ReadyForM1Ui=NO；UX-04～06未实施。** 历史M0/WGC BLOCKED保留。

当前交付与下一条命令（本地：`../autoqa/README.md`） · 本轮逐步expected/actual（本地：`../../artifacts/autoqa/recheck-20260923T063824Z-daf02dbb/business-results.json`） · 预算（本地：`../../artifacts/autoqa/recheck-20260923T063824Z-daf02dbb/budget.json`） · 环境（本地：`../../artifacts/autoqa/recheck-20260923T063824Z-daf02dbb/environment-status.json`） · 24格状态（本地：`../../artifacts/autoqa/recheck-20260923T063824Z-daf02dbb/acceptance-matrix.json`） · 既有验证核验（本地：`../../artifacts/autoqa/recheck-20260923T063824Z-daf02dbb/validation-verification.json`）。原始运行只读，生产代码、夹具及未提交成果不变。
