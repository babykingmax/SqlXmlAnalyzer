using SqlXmlAnalyzer.Core.Models;

namespace SqlXmlAnalyzer.Core.Services;

/// <summary>Joins only explicit Query Store relationships in the same complete source scope.</summary>
public sealed class PlanVariantRelationshipIndex
{
    private PlanVariantRelationshipIndex(IReadOnlyList<PlanVariantRelationship> relationships) => Relationships = relationships;
    public IReadOnlyList<PlanVariantRelationship> Relationships { get; }

    public IReadOnlyList<PlanVariantRelationship> Find(PlanStatementKey statement) =>
        Array.AsReadOnly(Relationships.Where(r => r.NavigationTargets.Any(t => t.Statement == statement)).ToArray());

    public static PlanVariantRelationshipIndex Build(IEnumerable<PlanVariantFacts> facts,
        IEnumerable<PlanVariantSourceIdentity>? identities = null, IEnumerable<QueryStoreVariantLink>? links = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(facts);
        cancellationToken.ThrowIfCancellationRequested();
        var all = facts.Distinct().ToArray();
        var uncertain = all.Where(f => f.HasConflictingEvidence || f.Role == PlanVariantRole.Unknown).ToHashSet();
        var notes = all.ToDictionary(f => f, _ => new HashSet<string>(StringComparer.Ordinal));
        foreach (var group in all.GroupBy(f => f.Location.Statement).Where(g => g.Count() > 1))
            foreach (var fact in group) { uncertain.Add(fact); notes[fact].Add("同一语句位置提供了不同事实，未自动选择。"); }
        var identityByStatement = new Dictionary<PlanStatementKey, PlanVariantSourceIdentity>();
        foreach (var group in (identities ?? []).GroupBy(i => i.Statement))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var unique = group.Distinct().ToArray();
            if (unique.Length != 1 || string.IsNullOrWhiteSpace(unique[0].SourceScope) || unique[0].QueryId <= 0 || unique[0].PlanId <= 0)
            {
                foreach (var fact in all.Where(f => f.Location.Statement == group.Key))
                { uncertain.Add(fact); notes[fact].Add("导入来源身份缺失或相互冲突，不能核验关系。"); }
                continue;
            }
            identityByStatement[group.Key] = unique[0];
        }
        PlanVariantSourceIdentity? Identity(PlanVariantFacts fact) => fact.Location.Statement is { } key
            ? identityByStatement.GetValueOrDefault(key) : null;
        var edges = new List<(PlanVariantFacts Parent, PlanVariantFacts Child)>();
        foreach (var link in (links ?? []).Distinct())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(link.SourceScope) || link.ParentQueryId <= 0 || link.DispatcherPlanId <= 0
                || link.VariantQueryId <= 0 || link.ParentQueryId == link.VariantQueryId) continue;
            var parents = all.Where(f => Identity(f) is { } id && id.SourceScope == link.SourceScope
                && id.QueryId == link.ParentQueryId && id.PlanId == link.DispatcherPlanId).ToArray();
            var children = all.Where(f => Identity(f) is { } id && id.SourceScope == link.SourceScope
                && id.QueryId == link.VariantQueryId).ToArray();
            if (parents.Length == 1 && children.Length == 1 && parents[0].Role == PlanVariantRole.Dispatcher
                && children[0].Role == PlanVariantRole.Variant && !uncertain.Contains(parents[0]) && !uncertain.Contains(children[0]))
            {
                edges.Add((parents[0], children[0]));
                continue;
            }
            bool ambiguous = parents.Length > 1 || children.Length > 1
                || parents.Any(p => p.Role != PlanVariantRole.Dispatcher) || children.Any(c => c.Role != PlanVariantRole.Variant);
            foreach (var fact in parents.Concat(children))
            {
                notes[fact].Add(ambiguous ? "显式关系存在多个候选或与计划角色冲突，未自动选择。"
                    : "显式关系指向的父计划或变体未导入，关系有缺口。");
                if (ambiguous) uncertain.Add(fact);
            }
        }
        foreach (var multiple in edges.GroupBy(e => e.Child).Where(g => g.Select(e => e.Parent).Distinct().Count() > 1))
        {
            uncertain.Add(multiple.Key);
            notes[multiple.Key].Add("同一变体指向不同分发计划，关系待确认。");
            foreach (var edge in multiple) { uncertain.Add(edge.Parent); notes[edge.Parent].Add("变体关系指向多个父计划，未合并。"); }
        }
        var result = new List<PlanVariantRelationship>();
        var included = new HashSet<PlanVariantFacts>();
        foreach (var group in edges.Distinct().Where(e => !uncertain.Contains(e.Parent) && !uncertain.Contains(e.Child)).GroupBy(e => e.Parent))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variants = group.Select(e => e.Child).Distinct().ToArray();
            bool missing = notes[group.Key].Count > 0 || variants.Any(v => notes[v].Count > 0);
            var state = missing ? PlanVariantRelationshipState.Unconfirmed : PlanVariantRelationshipState.Complete;
            var combinedNotes = notes[group.Key].Concat(variants.SelectMany(v => notes[v])).Distinct(StringComparer.Ordinal).ToArray();
            result.Add(new(state, group.Key, Array.AsReadOnly(variants),
                Array.AsReadOnly(new[] { group.Key.Location }.Concat(variants.Select(v => v.Location)).ToArray()),
                missing ? "已核验部分父子关系，仍有未导入的关联计划。" : $"已核验已导入的父分发计划与 {variants.Length} 个变体；这不表示所有可能变体均已收集。",
                Array.AsReadOnly(combinedNotes)));
            included.Add(group.Key);
            foreach (var variant in variants) included.Add(variant);
        }
        foreach (var fact in all.Where(f => !included.Contains(f)))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var state = uncertain.Contains(fact) ? PlanVariantRelationshipState.Unconfirmed : fact.Role switch
            {
                PlanVariantRole.Dispatcher => PlanVariantRelationshipState.DispatcherOnly,
                PlanVariantRole.Variant => PlanVariantRelationshipState.VariantOnly,
                _ => PlanVariantRelationshipState.Unconfirmed
            };
            string summary = state switch
            {
                PlanVariantRelationshipState.DispatcherOnly => "仅父分发计划：未提供已核验的子变体关系。",
                PlanVariantRelationshipState.VariantOnly => "仅子变体：未提供已核验的父分发计划关系。",
                _ => "关系待确认：输入身份或关系证据不足／冲突。"
            };
            result.Add(new(state, fact.Role == PlanVariantRole.Dispatcher ? fact : null,
                fact.Role == PlanVariantRole.Dispatcher ? Array.Empty<PlanVariantFacts>() : Array.AsReadOnly(new[] { fact }),
                Array.AsReadOnly(new[] { fact.Location }), summary, Array.AsReadOnly(notes[fact].ToArray())));
        }
        Logger.Debug("ENH-A03: 已建立显式来源约束的计划关系索引。");
        return new(Array.AsReadOnly(result.ToArray()));
    }
}
