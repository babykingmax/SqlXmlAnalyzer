using System.Collections.Immutable;
using System.Data;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlXmlAnalyzer.Application.Experiments;

public sealed record ExperimentSqlShape(ImmutableArray<string> Parameters, ImmutableArray<(string Schema, string Table)> Tables);

public static class ExperimentSqlPolicy
{
    public static ExperimentSqlShape Analyze(string sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || sql.Length > 65536) throw new InvalidDataException("EXPERIMENT_SQL_INVALID：SQL 必须为 1～65536 字符。");
        var parser = new TSql160Parser(true);
        var tokens = parser.GetTokenStream(new StringReader(sql), out var lexicalErrors);
        if (lexicalErrors.Count != 0 || tokens.Count > 4096) throw new InvalidDataException("EXPERIMENT_SQL_COMPLEXITY");
        int depth = 0;
        foreach (var token in tokens)
        {
            if (token.TokenType is TSqlTokenType.LeftParenthesis or TSqlTokenType.Case) { if (++depth > 32) throw new InvalidDataException("EXPERIMENT_SQL_COMPLEXITY"); }
            else if (token.TokenType is TSqlTokenType.RightParenthesis or TSqlTokenType.End) depth--;
        }
        var script = parser.Parse(new StringReader(sql), out var errors) as TSqlScript;
        if (errors.Count != 0 || script?.Batches.Count != 1 || script.Batches[0].Statements.Count != 1
            || script.Batches[0].Statements[0] is not SelectStatement select || select.Into != null)
            throw new InvalidDataException("EXPERIMENT_SQL_REJECTED：仅接受单条受限 SELECT。");
        var visitor = new PolicyVisitor(); script.Accept(visitor);
        if (visitor.Invalid) throw new InvalidDataException("EXPERIMENT_SQL_REJECTED：SQL 含未支持的语法、函数或数据来源。");
        return new(visitor.Parameters.Distinct(StringComparer.Ordinal).ToImmutableArray(), visitor.Tables.Distinct().ToImmutableArray());
    }

    private sealed class PolicyVisitor : TSqlFragmentVisitor
    {
        private static readonly HashSet<string> Allowed = new(("TSqlScript TSqlBatch SelectStatement QuerySpecification " +
            "SelectScalarExpression SelectStarExpression ColumnReferenceExpression MultiPartIdentifier Identifier IdentifierOrValueExpression SchemaObjectName " +
            "FromClause NamedTableReference WhereClause OrderByClause ExpressionWithSortOrder GroupByClause ExpressionGroupingSpecification " +
            "HavingClause TopRowFilter OffsetClause IntegerLiteral NumericLiteral RealLiteral MoneyLiteral StringLiteral BinaryLiteral NullLiteral " +
            "VariableReference BinaryExpression UnaryExpression ParenthesisExpression BooleanComparisonExpression BooleanBinaryExpression " +
            "BooleanNotExpression BooleanParenthesisExpression BooleanIsNullExpression BooleanTernaryExpression InPredicate LikePredicate " +
            "ExistsPredicate ScalarSubquery QueryParenthesisExpression BinaryQueryExpression QueryDerivedTable QualifiedJoin UnqualifiedJoin " +
            "JoinParenthesisTableReference FunctionCall CastCall ConvertCall SqlDataTypeReference CoalesceExpression NullIfExpression " +
            "SearchedCaseExpression SearchedWhenClause SimpleCaseExpression SimpleWhenClause").Split(' ', StringSplitOptions.RemoveEmptyEntries), StringComparer.Ordinal);
        private static readonly HashSet<string> Functions = new("COUNT COUNT_BIG SUM AVG MIN MAX ABS CEILING FLOOR ROUND LEN DATALENGTH LOWER UPPER LTRIM RTRIM SUBSTRING LEFT RIGHT ISNULL".Split(' '), StringComparer.OrdinalIgnoreCase);
        public bool Invalid;
        public readonly List<string> Parameters = [];
        public readonly List<(string Schema, string Table)> Tables = [];
        public override void Visit(TSqlFragment node)
        {
            if (!Allowed.Contains(node.GetType().Name)) Invalid = true;
            base.Visit(node);
        }
        public override void ExplicitVisit(SelectStatement node) { if (node.Into != null) Invalid = true; base.ExplicitVisit(node); }
        public override void ExplicitVisit(NamedTableReference node)
        {
            var name = node.SchemaObject;
            if (name.Identifiers.Count != 2 || name.Identifiers.Any(i => i.Value.Length > 128) || name.BaseIdentifier.Value.StartsWith('#') || node.TableHints.Count != 0) Invalid = true;
            else Tables.Add((name.SchemaIdentifier.Value, name.BaseIdentifier.Value));
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget != null || !Functions.Contains(node.FunctionName.Value) || node.OverClause != null) Invalid = true;
            base.ExplicitVisit(node);
        }
        public override void ExplicitVisit(UnqualifiedJoin node)
        { if (node.UnqualifiedJoinType != UnqualifiedJoinType.CrossJoin) Invalid = true; base.ExplicitVisit(node); }
        public override void ExplicitVisit(VariableReference node)
        { Parameters.Add(node.Name); base.ExplicitVisit(node); }
        public override void ExplicitVisit(SqlDataTypeReference node)
        {
            if (node.SqlDataTypeOption is SqlDataTypeOption.Sql_Variant or SqlDataTypeOption.Cursor or SqlDataTypeOption.Table) Invalid = true;
            base.ExplicitVisit(node);
        }
    }

    public static SqlParameter ToSqlParameter(ExperimentParameter parameter)
    {
        if (parameter == null || !Enum.IsDefined(parameter.Type) || !Regex.IsMatch(parameter.Name ?? "", "\\A@[A-Za-z_][A-Za-z0-9_]{0,63}\\z")
            || parameter.Value.ValueKind == JsonValueKind.Undefined
            || parameter.Type != SqlDbType.NVarChar && parameter.Size != 0
            || parameter.Type != SqlDbType.Decimal && parameter.Precision != 0
            || parameter.Type is not (SqlDbType.Decimal or SqlDbType.DateTime2) && parameter.Scale != 0)
            throw new InvalidDataException("EXPERIMENT_PARAMETER_INVALID");
        var result = new SqlParameter(parameter.Name, parameter.Type);
        try
        {
            bool isNull = parameter.Value.ValueKind == JsonValueKind.Null;
            object value = parameter.Type switch
            {
                SqlDbType.Int => isNull ? DBNull.Value : parameter.Value.GetInt32(),
                SqlDbType.BigInt => isNull ? DBNull.Value : parameter.Value.GetInt64(),
                SqlDbType.Bit => isNull ? DBNull.Value : parameter.Value.GetBoolean(),
                SqlDbType.NVarChar when parameter.Size is >= 1 and <= 4000 => isNull ? DBNull.Value : parameter.Value.GetString()!,
                SqlDbType.Decimal when parameter.Precision is >= 1 and <= 28 && parameter.Scale <= parameter.Precision => isNull ? DBNull.Value : ExactDecimal(parameter),
                SqlDbType.Date => isNull ? DBNull.Value : DateOnly.ParseExact(parameter.Value.GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue),
                SqlDbType.DateTime2 when parameter.Scale <= 7 => isNull ? DBNull.Value : DateTime.ParseExact(parameter.Value.GetString()!, "yyyy-MM-dd'T'HH:mm:ss.fffffff", CultureInfo.InvariantCulture, DateTimeStyles.None),
                SqlDbType.UniqueIdentifier => isNull ? DBNull.Value : parameter.Value.GetGuid(),
                _ => throw new InvalidDataException("EXPERIMENT_PARAMETER_TYPE_UNSUPPORTED")
            };
            if (value is string text && text.Length > parameter.Size) throw new InvalidDataException("EXPERIMENT_PARAMETER_TRUNCATION");
            if (value is decimal number)
            {
                decimal factor = Pow10(parameter.Scale);
                if (decimal.Truncate(number * factor) != number * factor || Math.Abs(number) >= Pow10(parameter.Precision - parameter.Scale))
                    throw new InvalidDataException("EXPERIMENT_PARAMETER_TRUNCATION");
            }
            if (value is DateTime dateTime && parameter.Type == SqlDbType.DateTime2 && dateTime.Ticks % (long)Pow10(7 - parameter.Scale) != 0)
                throw new InvalidDataException("EXPERIMENT_PARAMETER_TRUNCATION");
            result.Value = value; result.Size = parameter.Size; result.Precision = parameter.Precision; result.Scale = parameter.Scale;
            return result;
        }
        catch (Exception ex) when (ex is FormatException or InvalidOperationException or OverflowException)
        { throw new InvalidDataException("EXPERIMENT_PARAMETER_INVALID", ex); }
    }
    private static decimal ExactDecimal(ExperimentParameter parameter)
    {
        if (parameter.Value.ValueKind != JsonValueKind.Number) throw new InvalidDataException("EXPERIMENT_PARAMETER_INVALID");
        string raw = parameter.Value.GetRawText();
        if (raw.Length > 1024) throw new InvalidDataException("EXPERIMENT_PARAMETER_INVALID");
        int e = raw.IndexOfAny(['e', 'E']);
        string mantissa = e < 0 ? raw : raw[..e];
        int exponent = e < 0 ? 0 : int.Parse(raw.AsSpan(e + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        int point = mantissa.IndexOf('.');
        int fraction = point < 0 ? 0 : mantissa.Length - point - 1;
        string digits = mantissa.TrimStart('-').Replace(".", "").TrimStart('0');
        if (digits.Length == 0) return 0;
        string coefficient = digits.TrimEnd('0');
        long power = (long)exponent - fraction + digits.Length - coefficient.Length;
        long scaledPower = power + parameter.Scale;
        // Check the exact base-10 coefficient BEFORE any decimal conversion can round it.
        if (scaledPower < 0 || coefficient.Length + scaledPower > parameter.Precision)
            throw new InvalidDataException("EXPERIMENT_PARAMETER_TRUNCATION");
        decimal value = decimal.Parse(coefficient, CultureInfo.InvariantCulture);
        value = power >= 0 ? value * Pow10((int)power) : value / Pow10((int)-power);
        return raw[0] == '-' ? -value : value;
    }
    private static decimal Pow10(int exponent) { decimal value = 1; for (int i = 0; i < exponent; i++) value *= 10; return value; }
}
