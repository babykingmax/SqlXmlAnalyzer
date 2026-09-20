using System.Globalization;
using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Models;

namespace SqlXmlAnalyzer.Core.Services;

/// <summary>Reads statement-owned dispatcher metadata. Nested statements never leak evidence into their parent.</summary>
public sealed class PlanVariantFactsService
{
    public IReadOnlyList<PlanVariantFacts> Read(PlanDocument document, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(document);
        var facts = new List<PlanVariantFacts>();
        foreach (var statement in document.Statements)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var source = document.GetStatementSource(statement.Key);
            if (source == null) continue;
            var fact = Read(source, source.Name.Namespace, statement.Location, cancellationToken);
            if (fact != null) facts.Add(fact);
        }
        Logger.Debug("ENH-A03: 已读取语句级计划变体事实。");
        return Array.AsReadOnly(facts.ToArray());
    }

    public PlanVariantFacts? Read(XElement statement, XNamespace ns, PlanLocation location,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(ns);
        ArgumentNullException.ThrowIfNull(location);
        cancellationToken.ThrowIfCancellationRequested();
        var dispatchers = statement.Elements(ns + "Dispatcher").ToArray();
        var queryPlans = statement.Elements(ns + "QueryPlan").ToArray();
        var variantAttributes = queryPlans.Select(q => q.Attribute("QueryVariantID")).OfType<XAttribute>().ToArray();
        var hint = SystemGeneratedPlanHint.Read((string?)statement.Attribute("StatementText"), cancellationToken);
        if (dispatchers.Length == 0 && variantAttributes.Length == 0 && hint == null) return null;

        var notes = new List<string>();
        bool conflict = dispatchers.Length > 1 || queryPlans.Length > 1 || hint?.HasInvalidIdentity == true;
        int? variantId = null;
        string? rawId = variantAttributes.FirstOrDefault()?.Value;
        if (variantAttributes.Length == 1)
        {
            if (int.TryParse(rawId?.Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0)
                variantId = parsed;
            else { conflict = true; notes.Add("QueryPlan/@QueryVariantID 非法，不能确定变体身份。"); }
        }
        if (variantAttributes.Length > 1) { conflict = true; notes.Add("同一语句包含多个 QueryPlan 变体身份，关系待确认。"); }
        if (hint?.QueryVariantId is { } hintId)
        {
            if (variantId.HasValue && variantId != hintId) { conflict = true; notes.Add("XML 变体标识与系统提示冲突。"); }
            else variantId ??= hintId;
        }

        var predicates = new List<PlanVariantPredicate>();
        foreach (var dispatcher in dispatchers)
        {
            foreach (var predicate in dispatcher.Elements(ns + "ParameterSensitivePredicate"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? expression = (string?)predicate.Element(ns + "Predicate")?.Element(ns + "ScalarOperator")?.Attribute("ScalarString");
                predicates.Add(new("predicate_range", expression, (string?)predicate.Attribute("LowBoundary"),
                    (string?)predicate.Attribute("HighBoundary"), "Dispatcher/ParameterSensitivePredicate"));
            }
            // New OPPO XML fields are optional; unknown dispatcher children are ignored without guessing their semantics.
            foreach (var predicate in dispatcher.Elements(ns + "OptionalParameterPredicate"))
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? expression = (string?)predicate.Element(ns + "Predicate")?.Element(ns + "ScalarOperator")?.Attribute("ScalarString");
                predicates.Add(new("optional_predicate", expression, null, null, "Dispatcher/OptionalParameterPredicate"));
            }
        }
        if (hint != null)
        {
            predicates.AddRange(hint.Predicates.Select(p => new PlanVariantPredicate(p.Kind, p.Expression, null, null, "StatementText/PLAN PER VALUE")));
            notes.Add("PLAN PER VALUE 是系统生成的诊断元数据，不得作为可执行改写或手工提示。");
        }
        bool psp = predicates.Any(p => p.Kind == "predicate_range");
        bool oppo = predicates.Any(p => p.Kind == "optional_predicate");
        var feature = (psp, oppo) switch { (true, true) => PlanVariantFeature.PspAndOppo,
            (true, false) => PlanVariantFeature.Psp, (false, true) => PlanVariantFeature.Oppo, _ => PlanVariantFeature.Unknown };
        var role = conflict ? PlanVariantRole.Unknown : variantId > 0 ? PlanVariantRole.Variant
            : dispatchers.Length > 0 ? PlanVariantRole.Dispatcher : PlanVariantRole.Unknown;
        if (conflict) Logger.Warning("ENH-A03: 计划变体身份不完整或相互冲突，关系保持待确认。");
        if (feature == PlanVariantFeature.Unknown) notes.Add("存在多计划结构，但没有足够字段识别 PSP 或 OPPO。");
        notes.Add("父分发计划与子变体不处于相同性能比较层级；多个变体本身不是退化证据。");
        return new(location, role, feature, variantId, rawId, hint?.ObjectId, dispatchers.Length > 0,
            hint != null, conflict, Array.AsReadOnly(predicates.ToArray()), Array.AsReadOnly(notes.ToArray()));
    }
}
