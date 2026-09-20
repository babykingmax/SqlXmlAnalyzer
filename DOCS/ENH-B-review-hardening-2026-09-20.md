# ENH-B01～B05 审查修复与加固

本轮修复上次 review 的四项缺陷。只读采集边界、凭据处理和 G3 的外部验收要求保持有效。

## 修复

1. **目录导入与展示预算**：导入在构造模型前检查集合大小和目录结构；按四类 SQL 投影限制字段，拒绝重复字段、嵌套值、错误标量类型及超过 1 Mi 字符的单元格文本。目录总行数受请求 MaxRows 和 100000 行硬上限约束，另设 2000000 单元格上限。展示使用固定列和缓存 DataView，直接 Publish 同样校验，校验失败保留旧证据。兼容既有版本 1 包的已知字段缺失和 null 值，不接受未知字段。
2. **直方图边界**：binary/varbinary 使用带 0x 的十六进制；float/real 使用样式 3；money/smallmoney 保留四位小数；char/varchar 先恢复其基类型再转 Unicode，避免 sql_variant 直接转换时截断 8000 字符值。其余类型保留 ISO 日期/时区及原文本。所有查询仍为固定 SELECT，无数据库配置或数据写入。
3. **缓存计划状态**：预算说明单独加入 notices，不覆盖 Missing；SQL 在 TOP 限额前排除 null 计划。仍不把采集时间解释为执行时间，也不以估计计划冒充实际计划。
4. **A/B 快照**：复用 TuningSessionService.CaptureSnapshot 计算成本、算子数和缺失索引数，保留 XML 中的 SQL、采集时间、标题及文档副本，支持没有 QueryText 的缓存计划。回归测试同时验证会话保存、加载后的指标。

## 回归验证

新增 20 项单元测试，采集模块共 62 项。全量 Debug / Release 结果、真实 SQL 验证和崩溃验证详见 [本轮证据摘要](verification/ENH-B/hardening-20260920/summary.json)。

`Test-HistogramEncoding.ps1` 从构建后的生产程序集取得 Histogram 查询投影，以固定常量替代 DMV 数据源，覆盖 18 类边界：binary、8000 字节 varbinary、float、real、money、smallmoney、两类 decimal(38)、datetime2、datetimeoffset、date、time、8000 字符 varchar、4000 字符 Unicode、GUID、NULL、bigint、尾随空格。脚本仅执行常量 SELECT，不创建测试表、不更新统计、不启用配置。分别在本机 SQL Server 2025 和 SQL Server 2019 LocalDB 验证。

真实 AdventureWorks2025 采集再次检查生产 SQL 和证据包 Validate；数据来源为活动系统，数量可以随时间变化。该数据库未开启 LAST_QUERY_PLAN_STATS，因此整体 Partial 和对应 NotEnabled 是预期降级。

继续复用统一异常、日志和进程外 minidump：输入/预算错误使用 InvalidDataException 和既有错误日志，不制造崩溃转储；未知异常及真实进程崩溃仍经过原诊断边界。Debug 记录 DEBUG/WARN/ERROR/CRITICAL，Release 仅 ERROR/CRITICAL，由两配置全量测试及真实崩溃探针验证。

G3 仍为 **PendingExternalAcceptance**：SQL Server 2022、受限 SQL 登录、启用实际计划后的淘汰场景、真实网络故障/服务器取消观察，以及人工多 DPI 操作验收尚未完成。

## 检索与采用依据

按用户要求先查 Microsoft 官方资料，再查支持博客和公开实现：

- [Microsoft CAST/CONVERT](https://learn.microsoft.com/en-us/sql/t-sql/functions/cast-and-convert-transact-sql?view=sql-server-ver17)：浮点样式 3 的无损语义、二进制样式及金额精度。
- [Microsoft sys.dm_db_stats_histogram](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-db-stats-histogram-transact-sql?view=sql-server-ver17)：range_high_key 是 sql_variant，边界必须保留数据类型。
- [Microsoft 最近实际计划 DMV](https://learn.microsoft.com/en-us/sql/relational-databases/system-dynamic-management-objects/sys-dm-exec-query-plan-stats-transact-sql?view=sql-server-ver17)：空结果、缓存淘汰、简化计划和权限差异。
- [Microsoft 数据库支持博客公开案例](https://techcommunity.microsoft.com/blog/azuredbsupport/how-to-capture-the-actual-execution-plan-in-azure-sql-database/3601945)：实际计划采集的开启条件和诊断语义；未执行文章中的 ALTER 配置命令。
- 通过用户指定的 GitHub 插件检索并读取 [First Responder Kit 的计划比较实现（固定版本）](https://github.com/BrentOzarULTD/SQL-Server-First-Responder-Kit/blob/f04cf16b570536f8b0901ddd8947b148a17c3319/OptionalScripts/sp_BlitzPlanCompare.sql)，核对实际计划缺失与估计计划的区分。本项目保留明确的 Missing，不引入该脚本、不执行存储过程、不增加依赖。

这些资料支持数据类型和 DMV 语义；目录行数、字段和展示预算是本项目的防护策略。长 varchar 截断由真实 SQL 反例确认。
