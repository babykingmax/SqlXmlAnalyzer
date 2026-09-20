# ENH-C01～C05 审查修复与加固

本次修复上一轮 review 确认的 5 项 P2。原 G4 初验摘要保留为历史；本轮证据位于 `verification/ENH-C/review-hardening/`。

| 问题 | 修复与回归 |
| --- | --- |
| Decimal 在校验前舍入 | 从 JSON 十进制系数、指数和小数位精确判定声明类型能否表示；拒绝下溢、舍入、指数溢出和超预算输入；允许等值科学计数法及尾零。 |
| 表名污染 IO/TIME | 以单条 SqlError 为单位识别表统计消息，先隔离完整对象名称，再读取 Scan count 后的普通页逻辑读；名称中的引号、换行和伪 TIME 标题不能成为指标；不识别的表消息不发布部分总数。 |
| 环境证据缺失仍可比 | 档案校验和比较共用环境完整性检查：语言非空、日期格式为 SQL Server 六种合法值、DATEFIRST 为 1～7、目录指纹为 64 位十六进制。 |
| 导入后无法核对输入 | 档案页增加只读原始定义，展示 SQL、类型化参数、运行预算、数据状态和人工索引附件；第一页明确标为新实验，导入不授予再次执行的权限。小窗口可滚动。 |
| 收尾异常丢失样本 | 抽出生产使用的收尾边界，覆盖 reader 释放、观察连接故障、统计关闭失败、收尾取消和超时；保留开始时间、行数、字节数、消息、指标及计划。统计关闭失败后重新确认空闲，不能确认则标记 CleanupUncertain。 |

新增 35 项单元回归，包含收尾成功及故障注入；真实引擎探针增加中英文特殊表名用例。未知异常继续调用共享 minidump 诊断器；DEBUG 写 DEBUG／WARN／ERROR／CRITICAL，Release 仅写 ERROR／CRITICAL。

## 验证

最终 Debug／Release 构建均零警告、零错误；全量测试各 **3569 项通过、零失败、零跳过**（本轮新增 35 项）。SQL Server 2019／2025 隔离验收各 **23 项通过**；WPF 三页零绑定错误；双配置 **10 项 minidump 验收通过**，cdb 已校验异常上下文。最初补强的 UI 测试曾因 JsonElement 对象身份比较失败，已改为比较原始 JSON 内容；最终有效 TRX 为两配置的 `verified.trx`。

最终结果及源码／二进制绑定见 [本轮验收摘要](verification/ENH-C/review-hardening/summary.json)。本轮测试包括双配置完整构建和全量测试、SQL Server 2019／2025 各 23 项隔离验收、三页 WPF 渲染、双配置合计 10 项崩溃转储验收。收尾时间窗口由单元测试注入，未将它表述为物理断网验证；数据库案例运行在新建且最终删除的隔离 LocalDB 实例内。

## 检索依据

依用户优先顺序先查 Microsoft 官方文档，并通过 GitHub 插件核对 .NET 官方实现。官方资料已足以解释本轮问题，没有用社区意见代替可复现证据。

- [Decimal.Parse](https://learn.microsoft.com/en-us/dotnet/api/system.decimal.parse)：数值超出有效精度时可能发生舍入，不能把转换成功当作精确性证明。
- [SET STATISTICS IO](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-statistics-io-transact-sql)：表名与 Scan count、logical reads 是不同输出字段；普通页与 LOB 指标分别记录。
- [SqlCommand.Cancel](https://learn.microsoft.com/en-us/dotnet/api/microsoft.data.sqlclient.sqlcommand.cancel)：先取消再关闭 reader／连接；Cancel 本身不证明服务器请求已经结束。
- [SET DATEFORMAT](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-dateformat-transact-sql)、[SET DATEFIRST](https://learn.microsoft.com/en-us/sql/t-sql/statements/set-datefirst-transact-sql)：环境字段的合法范围。
- [dotnet/runtime v8.0.0 Utf8JsonReader.TryGet.cs](https://github.com/dotnet/runtime/blob/v8.0.0/src/libraries/System.Text.Json/src/System/Text/Json/Reader/Utf8JsonReader.TryGet.cs)：核对 JSON 数值进入 decimal 转换的官方调用路径。
