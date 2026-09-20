namespace SqlXmlAnalyzer.Application.Collection;

public enum IndexRelationship { SameDefinition, PossibleCoverage, PartialOverlap, Different, IncompleteCatalog }

public static class IndexCatalogComparison
{
    public static IndexRelationship Compare(DatabaseIdentity leftDatabase, CatalogSnapshot left, int leftIndex,
        DatabaseIdentity rightDatabase, CatalogSnapshot right, int rightIndex)
    {
        if (!left.CompleteVisibility || !right.CompleteVisibility || leftDatabase.DatabaseGuid == null
            || leftDatabase.Server != rightDatabase.Server || leftDatabase.DatabaseGuid != rightDatabase.DatabaseGuid
            || leftDatabase.DatabaseId != rightDatabase.DatabaseId || leftDatabase.Database != rightDatabase.Database
            || leftDatabase.ReplicaId != rightDatabase.ReplicaId || left.ObjectId != right.ObjectId
            || left.Schema != right.Schema || left.Table != right.Table || left.CollectedUtc != right.CollectedUtc)
            return IndexRelationship.IncompleteCatalog;
        var a = left.Indexes.Where(r => r.Number("index_id") == leftIndex).ToArray();
        var b = right.Indexes.Where(r => r.Number("index_id") == rightIndex).ToArray();
        if (a.Length == 0 || b.Length == 0 || a.Concat(b).Any(r => r.Flag("is_disabled") || r.Flag("is_hypothetical")
            || r.Text("type_desc") is not ("CLUSTERED" or "NONCLUSTERED"))) return IndexRelationship.IncompleteCatalog;
        string[] metadata = ["type_desc", "is_unique", "is_primary_key", "is_unique_constraint", "has_filter", "filter_definition"];
        var keysA = Keys(a); var keysB = Keys(b);
        if (keysA.Length == 0 || keysB.Length == 0) return IndexRelationship.IncompleteCatalog;
        var includesA = Includes(a); var includesB = Includes(b);
        bool sameMetadata = metadata.All(m => a[0].Text(m) == b[0].Text(m));
        if (sameMetadata && keysA.SequenceEqual(keysB) && includesA.SetEquals(includesB)) return IndexRelationship.SameDefinition;
        if (sameMetadata && keysA.SequenceEqual(keysB.Take(keysA.Length)) && includesA.IsSubsetOf(includesB)) return IndexRelationship.PossibleCoverage;
        return a.Select(r => r.Number("column_id")).Intersect(b.Select(r => r.Number("column_id"))).Any()
            ? IndexRelationship.PartialOverlap : IndexRelationship.Different;
    }
    private static string[] Keys(IEnumerable<EvidenceRow> rows) => rows.Where(r => r.Number("key_ordinal") > 0)
        .OrderBy(r => r.Number("key_ordinal")).Select(r => $"{r.Number("column_id")}:{r.Flag("is_descending_key")}").ToArray();
    private static HashSet<long> Includes(IEnumerable<EvidenceRow> rows) => rows.Where(r => r.Flag("is_included_column")).Select(r => r.Number("column_id")).ToHashSet();
}
