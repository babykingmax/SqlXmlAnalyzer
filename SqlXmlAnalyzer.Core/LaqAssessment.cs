using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Core;

/// <summary>A separately captured database observation. Deadlock XML does not contain these settings.</summary>
public sealed record LaqDatabaseEvidence(string Dbid, bool? AdrEnabled, bool? OptimizedLockingEnabled,
    bool? ReadCommittedSnapshotEnabled, bool? LaqComponentEnabled = null, DateTimeOffset? ObservedAt = null,
    string? DatabaseName = null);

public enum LaqStatementStatus { Unknown, NotApplicable, PossiblyActive }

/// <summary>PossiblyActive is an eligibility assessment, never proof that LAQ ran for this statement.</summary>
public sealed record LaqAssessment(string ProcessId, string Dbid, LaqStatementStatus Status,
    bool TidLockObserved, bool? DatabaseComponentEnabled, string SqlEvidence,
    IReadOnlyList<string> Reasons);

public static class LaqAssessmentService
{
    public static IReadOnlyList<LaqAssessment> Assess(DeadlockGraph graph,
        IReadOnlyList<LaqDatabaseEvidence>? databaseEvidence = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var results = new List<LaqAssessment>(graph.Processes.Count);
        foreach (DeadlockProcess process in graph.Processes)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LockResource[] involved = graph.Resources.Where(resource =>
                resource.Owners.Any(owner => owner.Id == process.Id)
                || resource.Waiters.Any(waiter => waiter.Id == process.Id)).ToArray();
            bool tidObserved = involved.Any(resource => resource.LockType.Equals("xactlock", StringComparison.OrdinalIgnoreCase));
            (string sql, string source) = StatementText(process);
            SqlFacts facts = AnalyzeSql(sql);
            cancellationToken.ThrowIfCancellationRequested();
            string dbid = process.RawFields.TryGetValue("currentdb", out string? currentDb) ? currentDb ?? "" : "";
            string[] resourceDatabases = involved.Select(resource => resource.Dbid)
                .Where(value => value.Length > 0).Distinct(StringComparer.Ordinal).Take(2).ToArray();
            string? databaseMappingWarning = null;
            if (facts.TargetDatabaseName is { } targetDatabase
                && (dbid.Length == 0 || !targetDatabase.Equals(process.CurrentDbName, StringComparison.OrdinalIgnoreCase)))
            {
                LaqDatabaseEvidence[] named = databaseEvidence?.Where(item =>
                    targetDatabase.Equals(item.DatabaseName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray() ?? [];
                dbid = named.Length == 1 ? named[0].Dbid : "";
                if (dbid.Length == 0)
                    databaseMappingWarning = "DML 目标库与进程 currentdb 不同，缺少唯一的目标库名称配置证据。";
            }
            else if (facts.TargetDatabaseName == null && dbid.Length > 0
                && resourceDatabases.Any(value => value != dbid))
            {
                dbid = "";
                databaseMappingWarning = "死锁资源 dbid 与进程 currentdb 不一致，无法安全确定 DML 目标库。";
            }
            else if (dbid.Length == 0)
                databaseMappingWarning = "进程 currentdb 缺失，不能仅凭等待资源 dbid 推断 DML 目标库。";
            LaqDatabaseEvidence[] matches = dbid.Length > 0 && databaseEvidence != null
                ? databaseEvidence.Where(item => item.Dbid == dbid).Take(2).ToArray() : [];
            LaqDatabaseEvidence? observation = matches.Length == 1 ? matches[0] : null;
            var reasons = new List<string>();
            if (tidObserved) reasons.Add("观察到 XACT/TID 锁；这不能单独证明 LAQ 已用于该语句。");
            if (databaseMappingWarning != null)
            {
                reasons.Add(databaseMappingWarning);
                Logger.Warning("LAQ 目标数据库身份无法唯一对应；配置证据未用于肯定判断。");
            }
            if (matches.Length > 1) reasons.Add("同一数据库有多份配置快照，无法选定唯一观察值。");
            if (observation == null) reasons.Add("缺少可按 dbid 对应的 ADR、优化锁和 RCSI 配置证据。");
            else if (observation.ObservedAt != null)
                reasons.Add($"数据库配置观察时间：{observation.ObservedAt:O}；历史死锁发生时配置可能不同。");

            bool? readCommitted = ReadCommitted(process.Isolationlevel);
            if (readCommitted == false) reasons.Add("进程隔离级别不是 READ COMMITTED，LAQ 不适用。");
            else if (readCommitted == null) reasons.Add("进程隔离级别未知，无法确认 LAQ 条件。");

            if (source == "inputbuf") reasons.Add("inputbuf 可能包含批次而非当前精确语句；仅作线索。");
            if (facts.Reason != null) reasons.Add(facts.Reason);
            if (observation?.AdrEnabled == false) reasons.Add("数据库快照显示 ADR 关闭。");
            if (observation?.OptimizedLockingEnabled == false) reasons.Add("数据库快照显示优化锁关闭。");
            if (observation?.ReadCommittedSnapshotEnabled == false) reasons.Add("数据库快照显示 RCSI 关闭。");
            if (observation?.LaqComponentEnabled == false) reasons.Add("locking_stats 观察显示 LAQ 组件关闭。");
            if (observation?.LaqComponentEnabled == true) reasons.Add("locking_stats 观察显示数据库 LAQ 组件开启；不证明当前语句使用了 LAQ。");
            bool conflictingTimes = tidObserved && (observation?.AdrEnabled == false || observation?.OptimizedLockingEnabled == false);
            if (conflictingTimes) reasons.Add("配置快照与死锁中的 XACT 锁矛盾；可能不是同一时间点，不能据此断言事件时的配置。");
            bool snapshotDisabled = observation?.AdrEnabled == false || observation?.OptimizedLockingEnabled == false
                || observation?.ReadCommittedSnapshotEnabled == false || observation?.LaqComponentEnabled == false;
            if (snapshotDisabled)
            {
                reasons.Add("关闭状态来自另行采集的快照，不能据此断言死锁发生时 LAQ 不适用。");
                Logger.Warning("LAQ 配置快照显示关闭状态；事件时状态保持未知。");
            }
            reasons.Add("列存储索引、访问算子数量和动态 LAQ 反馈不能由死锁 XML 单独确认。");

            LaqStatementStatus status = readCommitted == false || (source == "executionStack" && facts.Excluded)
                ? LaqStatementStatus.NotApplicable
                : !snapshotDisabled && readCommitted == true && observation is { AdrEnabled: true, OptimizedLockingEnabled: true,
                    ReadCommittedSnapshotEnabled: true } && observation.LaqComponentEnabled != false
                    && source == "executionStack" && facts.Eligible
                    ? LaqStatementStatus.PossiblyActive : LaqStatementStatus.Unknown;
            results.Add(new(process.Id, dbid, status, tidObserved, observation?.LaqComponentEnabled,
                source, Array.AsReadOnly(reasons.ToArray())));
        }
        Logger.Debug($"LAQ 条件评估完成；进程={results.Count}，可能适用={results.Count(item => item.Status == LaqStatementStatus.PossiblyActive)}，证据不足={results.Count(item => item.Status == LaqStatementStatus.Unknown)}。");
        return Array.AsReadOnly(results.ToArray());
    }

    private static bool? ReadCommitted(string isolation)
    {
        if (string.IsNullOrWhiteSpace(isolation)) return null;
        string normalized = isolation.Trim().ToLowerInvariant();
        if (normalized.StartsWith("read committed", StringComparison.Ordinal)) return true;
        return normalized.StartsWith("read uncommitted", StringComparison.Ordinal)
            || normalized.StartsWith("repeatable read", StringComparison.Ordinal)
            || normalized.StartsWith("serializable", StringComparison.Ordinal)
            || normalized.StartsWith("snapshot", StringComparison.Ordinal) ? false : null;
    }

    private static (string Sql, string Source) StatementText(DeadlockProcess process)
    {
        string? frame = process.ExecutionStack.FirstOrDefault()?.Statement;
        if (!string.IsNullOrWhiteSpace(frame) && frame != "[隐藏代码]") return (frame, "executionStack");
        return (process.Inputbuf, string.IsNullOrWhiteSpace(process.Inputbuf) ? "none" : "inputbuf");
    }

    private sealed record SqlFacts(bool Eligible, bool Excluded, string? Reason, string? TargetDatabaseName = null);

    private static SqlFacts AnalyzeSql(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql)) return new(false, false, "缺少可解析的当前 SQL 语句。");
        if (sql.Length > 64_000) return new(false, false, "SQL 文本超过 LAQ 语句分析预算。");
        try
        {
            using var reader = new StringReader(sql);
            var script = new TSql160Parser(true).Parse(reader, out var errors) as TSqlScript;
            if (errors.Count > 0 || script == null)
            {
                Logger.Warning("LAQ 当前语句无法可靠解析；状态保持未知。");
                return new(false, false, "SQL 语法无法可靠解析，未推断 LAQ 语句条件。");
            }
            TSqlStatement[] statements = script.Batches.SelectMany(batch => batch.Statements).ToArray();
            if (statements.Length != 1) return new(false, false, "SQL 文本不是唯一语句，无法确定死锁时正在执行的语句形式。");
            TSqlStatement statement = statements[0];
            if (statement is MergeStatement) return new(false, true, "MERGE 语句不使用 LAQ。");
            if (statement is UpdateStatement update)
            {
                if (update.UpdateSpecification.SetClauses.OfType<AssignmentSetClause>().Any(clause => clause.Variable != null))
                    return new(false, true, "UPDATE 包含变量赋值，LAQ 不适用。");
                return ForTarget(update.UpdateSpecification.Target, update.UpdateSpecification.FromClause,
                    Output(update.UpdateSpecification.OutputClause, update.UpdateSpecification.OutputIntoClause),
                    update.WithCtesAndXmlNamespaces?.CommonTableExpressions);
            }
            if (statement is DeleteStatement delete)
                return ForTarget(delete.DeleteSpecification.Target, delete.DeleteSpecification.FromClause,
                    Output(delete.DeleteSpecification.OutputClause, delete.DeleteSpecification.OutputIntoClause),
                    delete.WithCtesAndXmlNamespaces?.CommonTableExpressions);
            if (statement is InsertStatement insert)
                return ForTarget(insert.InsertSpecification.Target, null,
                    Output(insert.InsertSpecification.OutputClause, insert.InsertSpecification.OutputIntoClause));
            return new(false, true, "当前语句不是可使用 LAQ 的 INSERT、UPDATE 或 DELETE。");
        }
        catch (Exception exception) when (ExceptionPolicy.IsExpected(exception) || exception is ArgumentException)
        {
            Logger.Warning("LAQ 当前语句解析发生可恢复错误；状态保持未知。");
            return new(false, false, "SQL 解析失败，未推断 LAQ 语句条件。");
        }
    }

    private static SqlFacts Output(OutputClause? output, OutputIntoClause? into)
    {
        if (output != null) return new(false, true, "OUTPUT 返回结果集，LAQ 不适用。");
        if (into?.IntoTable is VariableTableReference) return new(false, true, "OUTPUT 写入表变量，LAQ 不适用。");
        return new(true, false, "语句形式未发现已知的 LAQ 排除条件；这不证明实际使用了 LAQ。");
    }

    private static SqlFacts ForTarget(TableReference? target, FromClause? fromClause, SqlFacts facts,
        IEnumerable<CommonTableExpression>? commonTableExpressions = null)
    {
        if (facts.Excluded) return facts;
        if (target is VariableTableReference) return new(false, true, "DML 目标是表变量，LAQ 不适用。");
        if (target is not NamedTableReference named || named.SchemaObject?.BaseIdentifier == null)
            return new(false, false, "无法可靠识别 DML 目标表，LAQ 条件保持未知。");
        string targetName = named.SchemaObject.BaseIdentifier.Value;
        if (targetName.StartsWith("#", StringComparison.Ordinal))
            return new(false, true, "DML 修改临时表；优化锁不适用于临时表。");
        if (named.TableHints.Any(hint => IsConflictingHint(hint.HintKind)))
            return new(false, true, "检测到 DML 目标表的冲突锁提示。");

        CommonTableExpression[] ctes = commonTableExpressions?.ToArray() ?? [];
        if (named.SchemaObject.Identifiers.Count == 1)
        {
            CommonTableExpression[] targetCtes = ctes.Where(cte =>
                targetName.Equals(cte.ExpressionName?.Value, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (targetCtes.Length > 0)
            {
                // A simple CTE over one named table has one identifiable write target.
                // Joined, nested and recursive CTEs need binding information not present in the XML.
                if (targetCtes.Length != 1 || fromClause != null
                    || targetCtes[0].QueryExpression is not QuerySpecification query
                    || query.FromClause?.TableReferences.Count != 1
                    || query.FromClause.TableReferences[0] is not NamedTableReference underlying
                    || underlying.SchemaObject?.BaseIdentifier == null
                    || underlying.SchemaObject.Identifiers.Count == 1 && ctes.Any(cte =>
                        underlying.SchemaObject.BaseIdentifier.Value.Equals(cte.ExpressionName?.Value,
                            StringComparison.OrdinalIgnoreCase)))
                {
                    Logger.Warning("LAQ CTE 修改目标无法唯一解析；状态保持未知。");
                    return new(false, false, "CTE 修改目标无法唯一对应到底层表，LAQ 条件保持未知。");
                }
                Logger.Debug("LAQ CTE 修改目标已对应单个底层表。");
                return ForTarget(underlying, null, facts);
            }
        }

        var collector = new NamedTableCollector();
        fromClause?.Accept(collector);
        // Only an unqualified UPDATE/DELETE target can name a FROM alias. A qualified
        // target names the object itself; a different source may reuse its base name as an alias.
        NamedTableReference[] byAlias = named.SchemaObject.Identifiers.Count == 1
            ? collector.Tables.Where(table =>
                targetName.Equals(table.Alias?.Value, StringComparison.OrdinalIgnoreCase)).ToArray()
            : [];
        if (byAlias.Length > 1)
            return new(false, false, "DML 目标别名不唯一，LAQ 条件保持未知。");
        NamedTableReference? fromTarget = byAlias.SingleOrDefault();
        if (fromTarget == null)
        {
            NamedTableReference[] sameName = collector.Tables.Where(table =>
                SameName(named.SchemaObject, table.SchemaObject)).ToArray();
            if (sameName.Length == 1) fromTarget = sameName[0];
            else if (sameName.Length > 1)
            {
                NamedTableReference[] unaliased = sameName.Where(table => table.Alias == null).ToArray();
                if (unaliased.Length == 1) fromTarget = unaliased[0];
            }
        }
        if (fromTarget == null && collector.Tables.Any(table =>
                CouldNameSame(named.SchemaObject, table.SchemaObject)
                && table.TableHints.Any(hint => IsConflictingHint(hint.HintKind))))
        {
            Logger.Warning("LAQ FROM 锁提示无法安全归属到 DML 目标；状态保持未知。");
            return new(false, false, "来源表的锁提示无法安全归属到 DML 目标，LAQ 条件保持未知。");
        }
        NamedTableReference[] matched = fromTarget == null ? [named] : [named, fromTarget];
        string[] databaseNames = matched.Select(table => table.SchemaObject.DatabaseIdentifier?.Value)
            .Where(value => !string.IsNullOrWhiteSpace(value)).Cast<string>()
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(2).ToArray();
        if (databaseNames.Length > 1)
            return new(false, false, "DML 目标库存在歧义，LAQ 条件保持未知。");
        string? databaseName = databaseNames.FirstOrDefault();
        if (databaseName?.Equals("tempdb", StringComparison.OrdinalIgnoreCase) == true)
            return new(false, true, "DML 修改 tempdb；优化锁不适用。");
        string[] hints = matched.SelectMany(table => table.TableHints)
            .Where(hint => IsConflictingHint(hint.HintKind)).Select(hint => hint.HintKind.ToString())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        if (hints.Length > 0)
            return new(false, true, "检测到 DML 目标表的冲突锁提示：" + string.Join(", ", hints) + "。");
        return facts with { TargetDatabaseName = databaseName };
    }

    private static bool SameName(SchemaObjectName left, SchemaObjectName right) =>
        left.Identifiers.Count == right.Identifiers.Count && left.Identifiers.Select(item => item.Value)
            .SequenceEqual(right.Identifiers.Select(item => item.Value), StringComparer.OrdinalIgnoreCase);

    private static bool CouldNameSame(SchemaObjectName left, SchemaObjectName right)
    {
        if (SameName(left, right)) return true;
        var shorter = left.Identifiers.Count < right.Identifiers.Count ? left.Identifiers : right.Identifiers;
        var longer = left.Identifiers.Count < right.Identifiers.Count ? right.Identifiers : left.Identifiers;
        return shorter.Select(item => item.Value).SequenceEqual(
            longer.Skip(longer.Count - shorter.Count).Select(item => item.Value), StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsConflictingHint(TableHintKind kind) => kind is
        TableHintKind.UpdLock or TableHintKind.ReadCommittedLock or TableHintKind.XLock
        or TableHintKind.HoldLock or TableHintKind.TabLockX or TableHintKind.Serializable
        or TableHintKind.RepeatableRead;

    private sealed class NamedTableCollector : TSqlFragmentVisitor
    {
        public List<NamedTableReference> Tables { get; } = [];
        public override void ExplicitVisit(NamedTableReference node)
        {
            Tables.Add(node);
        }
        public override void ExplicitVisit(QuerySpecification node) { /* Nested query aliases have their own scope. */ }
    }
}
