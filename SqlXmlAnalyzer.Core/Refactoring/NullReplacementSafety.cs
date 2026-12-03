using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlXmlAnalyzer.Core.Refactoring;

/// <summary>Literal evaluation cannot establish SQL type coercion, length or collation.</summary>
public static class NullReplacementSafety
{
    public const string ReasonCode = "UnprovenNullReplacementEquivalence";

    public static bool IsReplacement(ScalarExpression? expression) => expression is CoalesceExpression
        || expression is FunctionCall function && function.FunctionName?.Value.Equals("ISNULL", StringComparison.OrdinalIgnoreCase) == true;

    public static void RecordSkip(RefactorContext context, string ruleId) => context.SkipUnsafeRewrite(ruleId, ReasonCode,
        "保留 ISNULL/COALESCE；不能用字面量比较替代 SQL Server 的类型转换与 NULL 语义。",
        "需要列类型、长度、精度/标度、排序规则，以及默认值转换、截断、溢出和 NULL 的等价性证据。");
}
