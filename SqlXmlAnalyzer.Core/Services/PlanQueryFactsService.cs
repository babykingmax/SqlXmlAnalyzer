using System.Globalization;
using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Models;

namespace SqlXmlAnalyzer.Core.Services;

/// <summary>Reads parameter and wait evidence in one exact QueryPlan scope.</summary>
public sealed class PlanQueryFactsService(IUnexpectedErrorReporter? unexpectedErrors = null)
{
    public const int MaximumFacts = 10_000;
    public const int MaximumLiteralCharacters = 16_384;

    public IReadOnlyList<PlanQueryFacts> Read(PlanDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        cancellationToken.ThrowIfCancellationRequested();
        var result = new List<PlanQueryFacts>();
        int count = 0;
        foreach (var plan in document.QueryPlans)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var facts = Read(document, plan, cancellationToken);
            count += facts.Parameters.Count + facts.Waits.Count;
            if (count > MaximumFacts) throw new DocumentBudgetExceededException("QueryFacts");
            result.Add(facts);
        }
        return result.AsReadOnly();
    }

    public PlanQueryFacts Read(PlanDocument document, PlanQueryPlan plan, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        ArgumentNullException.ThrowIfNull(plan);
        var source = document.GetQueryPlanSource(plan.Key) ?? throw new InvalidDataException("PLAN_SELECTION_NOT_FOUND");
        return Read(source, document.FindLocation(source)!, cancellationToken);
    }

    public PlanQueryFacts Read(XElement queryPlan, PlanLocation location, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(queryPlan);
        ArgumentNullException.ThrowIfNull(location);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            XNamespace ns = InputRecognitionService.ShowPlanNamespace;
            if (queryPlan.Name != ns + "QueryPlan" || location.QueryPlan == null || location.Operator != null)
                throw new InvalidDataException("PLAN_QUERY_FACT_SCOPE: 参数和等待事实需要精确 QueryPlan 位置。");
            var parameters = new List<PlanParameterFact>();
            var waits = new List<PlanWaitFact>();
            // These are schema-defined direct children. Descendants would leak evidence
            // from nested statements, other QueryPlans or foreign/internal payloads.
            foreach (var element in queryPlan.Elements(ns + "ParameterList").Elements(ns + "ColumnReference"))
            {
                CheckBudget(parameters.Count + waits.Count, cancellationToken);
                string? type = Attribute(element, "ParameterDataType", 128);
                var compiled = ParameterValueNormalizer.Read(type, Attribute(element, "ParameterCompiledValue", MaximumLiteralCharacters));
                var runtime = ParameterValueNormalizer.Read(type, Attribute(element, "ParameterRuntimeValue", MaximumLiteralCharacters));
                parameters.Add(new(Attribute(element, "Column", 1024), type, compiled, runtime,
                    ParameterValueNormalizer.Compare(compiled, runtime), location));
            }
            // A duplicate name is not an association we may resolve by first/last row.
            // SQL identifier collation is not established here, so preserve ordinal names.
            cancellationToken.ThrowIfCancellationRequested();
            var nameCounts = parameters.Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .GroupBy(p => p.Name!, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.Count(), StringComparer.Ordinal);
            int uncertainIdentities = 0;
            for (int i = 0; i < parameters.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var parameter = parameters[i];
                var state = string.IsNullOrWhiteSpace(parameter.Name) ? PlanMetricState.Missing
                    : nameCounts[parameter.Name] > 1 ? PlanMetricState.Ambiguous : PlanMetricState.Available;
                if (state == PlanMetricState.Available) continue;
                parameters[i] = parameter with { IdentityState = state, Comparison = ParameterComparison.Unknown };
                uncertainIdentities++;
            }
            foreach (var element in queryPlan.Elements(ns + "WaitStats").Elements(ns + "Wait"))
            {
                CheckBudget(parameters.Count + waits.Count, cancellationToken);
                waits.Add(new(Attribute(element, "WaitType", 1024), Counter(element, "WaitTimeMs", "ms"),
                    Counter(element, "WaitCount", "waits"), location));
            }
            int invalid = parameters.Count(p => p.CompiledValue.State == ParameterValueState.Invalid || p.RuntimeValue.State == ParameterValueState.Invalid)
                + waits.Count(w => w.TotalMilliseconds.State == PlanMetricState.Invalid || w.WaitCount.State == PlanMetricState.Invalid);
            if (invalid > 0) Logger.Warning($"ENH-A01: {invalid} 条参数或等待事实无效，相关比较保持未知。");
            if (uncertainIdentities > 0) Logger.Warning($"ENH-A01: {uncertainIdentities} 条参数身份缺失或重复，相关比较保持未知。");
            Logger.Debug($"ENH-A01: 已提取 QueryPlan 事实；参数 {parameters.Count}，等待 {waits.Count}。");
            cancellationToken.ThrowIfCancellationRequested();
            return new(location, parameters.AsReadOnly(), waits.AsReadOnly());
        }
        catch (Exception exception)
        {
            ExceptionPolicy.Describe(exception, "PlanQueryFactsService.Read", unexpectedErrors);
            throw;
        }
    }

    private static void CheckBudget(int count, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (count >= MaximumFacts) throw new DocumentBudgetExceededException("QueryFacts");
    }

    private static string? Attribute(XElement element, string name, int maximum)
    {
        string? text = (string?)element.Attribute(name);
        if (text?.Length > maximum) throw new DocumentBudgetExceededException("QueryFactLiteralCharacters");
        return text;
    }

    private static PlanMetric<decimal> Counter(XElement element, string name, string unit)
    {
        string? raw = Attribute(element, name, 128);
        // Showplan WaitStatType uses xsd:unsignedLong for both counters.
        bool valid = ulong.TryParse(raw == null ? default : raw.AsSpan().Trim(" \t\r\n"),
            NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out ulong value);
        return new(valid ? value : null, valid ? PlanMetricState.Available : raw == null ? PlanMetricState.Missing : PlanMetricState.Invalid,
            unit, $"QueryPlan/WaitStats/Wait/@{name}", PlanMetricKind.Actual, PlanMetricAggregation.Attribute);
    }
}
