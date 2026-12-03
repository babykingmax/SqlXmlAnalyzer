using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SqlXmlAnalyzer.Core.Services;

public sealed record SystemGeneratedPlanHintFacts(int? ObjectId, int? QueryVariantId,
    bool HasInvalidIdentity, IReadOnlyList<(string Kind, string Expression)> Predicates);

/// <summary>Reads diagnostic PLAN PER VALUE metadata without treating it as an application query hint.</summary>
public static class SystemGeneratedPlanHint
{
    public static bool Contains(string? sql) => Read(sql) != null;

    public static SystemGeneratedPlanHintFacts? Read(string? sql, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(sql) || !sql.Contains("PLAN", StringComparison.OrdinalIgnoreCase)) return null;
        cancellationToken.ThrowIfCancellationRequested();
        using var reader = new StringReader(sql);
        var tokens = new TSql160Parser(true).GetTokenStream(reader, out var tokenErrors)
            .Where(t => t.TokenType is not (TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment
                or TSqlTokenType.MultilineComment or TSqlTokenType.EndOfFile)).ToArray();
        SystemGeneratedPlanHintFacts? found = null;
        for (int i = 0; i + 3 < tokens.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Is(tokens[i], "PLAN") || !Is(tokens[i + 1], "PER") || !Is(tokens[i + 2], "VALUE") || tokens[i + 3].Text != "(") continue;
            int? objectId = null, variantId = null;
            bool invalid = tokenErrors.Count > 0;
            var predicates = new List<(string Kind, string Expression)>();
            int depth = 1;
            for (int j = i + 4; j < tokens.Length && depth > 0; j++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (tokens[j].Text == "(") { depth++; continue; }
                if (tokens[j].Text == ")") { depth--; continue; }
                if (depth != 1) continue;
                if (Is(tokens[j], "ObjectID") || Is(tokens[j], "QueryVariantID"))
                {
                    bool isVariant = Is(tokens[j], "QueryVariantID");
                    bool valid = j + 2 < tokens.Length && tokens[j + 1].Text == "="
                        && int.TryParse(tokens[j + 2].Text, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
                        && (isVariant ? value > 0 : value >= 0);
                    int? parsed = valid ? int.Parse(tokens[j + 2].Text, CultureInfo.InvariantCulture) : null;
                    if (!valid || (isVariant ? variantId : objectId).HasValue) invalid = true;
                    if (isVariant) variantId = parsed; else objectId = parsed;
                }
                if ((Is(tokens[j], "optional_predicate") || Is(tokens[j], "predicate_range"))
                    && j + 1 < tokens.Length && tokens[j + 1].Text == "(")
                {
                    int end = j + 2, predicateDepth = 1;
                    while (end < tokens.Length && predicateDepth > 0)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (tokens[end].Text == "(") predicateDepth++;
                        if (tokens[end].Text == ")") predicateDepth--;
                        end++;
                    }
                    if (predicateDepth != 0) { invalid = true; continue; }
                    int startOffset = tokens[j + 1].Offset + 1;
                    int endOffset = tokens[end - 1].Offset;
                    predicates.Add((tokens[j].Text.ToLowerInvariant(), sql[startOffset..endOffset]));
                    j = end - 1;
                }
            }
            if (depth != 0 || variantId == null || objectId == null) invalid = true;
            if (found != null) return found with { HasInvalidIdentity = true };
            found = new(objectId, variantId, invalid, Array.AsReadOnly(predicates.ToArray()));
        }
        return found;
    }

    private static bool Is(TSqlParserToken token, string value) => string.Equals(token.Text, value, StringComparison.OrdinalIgnoreCase);
}
