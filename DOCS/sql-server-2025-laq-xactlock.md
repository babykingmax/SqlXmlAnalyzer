# SQL Server 2025 优化锁与 LAQ 死锁分析

## 验证范围（2026-09-24）

- 从本提交独立检出后，Debug 和 Release 的 `SqlXmlAnalyzer.sln` 完整构建均为 0 警告、0 错误。
- Debug 全量单元测试 3721 通过、0 失败、0 跳过；Release 中 LAQ 死锁与诊断日志相关的定向回归 58 通过。
- 验证覆盖 `<xactlock>` 等待图、底层资源、XEL 结构分组、LAQ 三态、DML 目标归属、CTE、跨库配置、JSON 导入错误及日志门禁。未以真实 SQL Server 2025 在线工作负载验证某条语句实际采用 LAQ。

## 输入和结论

SQL Server 2025 中优化锁默认关闭；启用它需要先启用 ADR，LAQ 还要求 RCSI。LAQ 在扫描 DML 目标行时用最新已提交版本先判断谓词，符合条件后再取修改锁。两个事务修改同一行仍会竞争，架构锁等其他锁也仍可能造成等待。隔离级别、锁提示和语句形式会限制 LAQ；升级 SQL Server 本身不会消除阻塞。

死锁 XML 中的 `<xactlock>` 表示事务 ID (TID) 锁资源。分析器保留外层 `xdesIdLow`、`xdesIdHigh`、`dbid` 和 owner/waiter 关系，并将 `<UnderlyingResource>` 下的 KEY、RID、PAGE 等资源解析为定位证据。等待图以外层 TID 锁建边，不把内层资源重复算作一个锁冲突。

`RULE_DEADLOCK_XACT` 报告 TID 资源和底层对象/索引线索，默认严重度为 `Medium`。`RULE_DEADLOCK_LAQ` 报告各进程的 LAQ 条件评估，默认严重度也为 `Medium`。两者是死锁诊断规则，不依赖 `RuleConfiguration.json` 的执行计划规则配置。

LAQ 评估有三种结果：

- `NotApplicable`：死锁事件捕获的隔离级别或可定位的当前语句显示已知排除条件。
- `PossiblyActive`：提供了同一 `dbid` 的 ADR、优化锁、RCSI 启用证据，进程为 `READ COMMITTED`，且执行栈中的单条 DML 未触发已知排除条件。这只表示**可能适用**，不证明该语句实际使用了 LAQ。
- `Unknown`：证据不足或无法安全对应。另行采集的配置快照显示关闭时，也不能断言历史死锁发生时必然关闭。仅有 `xactlock`、`XACT: ... KEY: ...`、`inputbuf` 或 SQL Server 2025 版本号均不能得出 LAQ 生效结论。

语句检查使用 ScriptDom 解析捕获的执行栈语句，识别 `MERGE`、目标表上的冲突锁提示、临时表、`UPDATE` 变量赋值，以及返回结果集或写入表变量的 `OUTPUT`。`UPDATE ... FROM` 中唯一的同名目标引用（有无别名均可）及多次引用时唯一的无别名引用会用于归属锁提示；其他联接来源表上的锁提示不直接否定目标表的 LAQ 条件。简单、单表 CTE 更新会追溯到底层表；多表或嵌套 CTE 无法安全确定写入目标时保持 `Unknown`。跨库 DML 只有在数据库名称能与快照唯一对应时才使用目标库配置；身份不明时保持 `Unknown`。无法从死锁 XML 判定列存储索引、访问算子数量、LAQ 动态反馈及谓词重检。因此即使显示 `PossiblyActive`，也应结合执行计划和运行时诊断确认。

## 提供数据库观察值

SQL Server 2025 可在对应数据库查询：

```sql
SELECT database_id,
       name,
       is_accelerated_database_recovery_on,
       is_optimized_locking_on,
       is_read_committed_snapshot_on
FROM sys.databases
WHERE database_id = DB_ID()
FOR JSON PATH;
```

把返回的 JSON 数组保存为 UTF-8 `.json` 文件，在死锁工作区点击“导入 LAQ 配置…”。`name` 用于对应显式跨库 DML，省略时此类语句保持未知。可选字段 `laq_component_enabled` 接受 `locking_stats` 对该数据库组件开关的观察值，`observed_at` 接受带时区的 ISO 时间。文件最多 64 KiB；相同 `database_id` 不可重复。导入后重新评估当前事件并更新诊断和报告，不修改原始 XDL/XEL。

核心 API 可接收这些**另行采集**的状态；`LaqComponentEnabled` 可填入 `locking_stats` 扩展事件对数据库 LAQ 组件的观察值：

```csharp
var observation = new LaqDatabaseEvidence(
    Dbid: "23",
    AdrEnabled: true,
    OptimizedLockingEnabled: true,
    ReadCommittedSnapshotEnabled: true,
    LaqComponentEnabled: true,
    ObservedAt: DateTimeOffset.UtcNow,
    DatabaseName: "Demo");
var analysis = new DeadlockAnalysisService(laqDatabaseEvidence: [observation]).Analyze(document);
```

数据库状态快照可能晚于死锁事件；`locking_stats` 的组件状态和聚合计数也不证明某条语句执行了 LAQ。桌面端离线载入 XDL/XEL 时不自动连接服务器，未导入配置快照则明确显示证据不足。

导入格式或文件访问错误以分类错误码记录并显示给用户。分析中的意外异常沿用应用统一异常边界和 Windows minidump 捕获；日志在 Debug 构建记录 Debug、Warning、Error、Critical，在 Release 构建只保留 Error、Critical。日志不包含原始 SQL 或导入文件内容。XEL 结构聚合遇到 `<UnderlyingResource>` 或底层锁节点的未知内容时单独保留事件，不合并到已知结构组。

参考：[微软优化锁说明](https://learn.microsoft.com/en-us/sql/relational-databases/performance/optimized-locking?view=sql-server-ver17)、[微软死锁图示例](https://learn.microsoft.com/en-us/sql/relational-databases/sql-server-deadlocks-guide?view=sql-server-ver17#optimized-locking-and-deadlocks)。
