using FluentAssertions;
using SqlXmlAnalyzer.Application.Collection;

namespace SqlXmlAnalyzer.Tests.Collection;

public class IndexCatalogComparisonTests
{
    private static DatabaseIdentity Database => new(Guid.NewGuid(), "server", "db", 5, "guid", null, "16.0", 160, DateTimeOffset.UtcNow);
    private static EvidenceRow Index(bool descending = false, bool unique = false, string? filter = null, bool constraint = false) => EvidenceRow.From(
        ("index_id", 1), ("type_desc", "NONCLUSTERED"), ("column_id", 2), ("key_ordinal", 1), ("is_descending_key", descending),
        ("is_unique", unique), ("is_primary_key", constraint), ("is_unique_constraint", constraint), ("has_filter", filter != null), ("filter_definition", filter));
    private static CatalogSnapshot Snapshot => new(DateTimeOffset.UtcNow, "dbo", "T", 2, true, [], [Index()], [], []);
    [Fact] public void Compare_ExactDefinitionsInSameSnapshotMatch()
    { var c = Snapshot; var d = Database; IndexCatalogComparison.Compare(d, c, 1, d, c, 1).Should().Be(IndexRelationship.SameDefinition); }
    [Theory] [InlineData(true, false, null, false)] [InlineData(false, true, null, false)] [InlineData(false, false, "[c] > 1", false)] [InlineData(false, false, null, true)]
    public void Compare_DirectionFilterUniquenessAndConstraintPreventExactMatch(bool descending, bool unique, string? filter, bool constraint)
    {
        var c = Snapshot; var d = Database;
        IndexCatalogComparison.Compare(d, c, 1, d, c with { Indexes = [Index(descending, unique, filter, constraint)] }, 1).Should().Be(IndexRelationship.PartialOverlap);
    }
    [Fact] public void Compare_CrossDatabaseSameNameCannotBeMerged()
    { var c = Snapshot; var d = Database; IndexCatalogComparison.Compare(d, c, 1, d with { DatabaseGuid = "other" }, c, 1).Should().Be(IndexRelationship.IncompleteCatalog); }
    [Fact] public void Compare_ChangedCaptureTimeOrVisibilityCannotProveCoverage()
    {
        var c = Snapshot; var d = Database;
        IndexCatalogComparison.Compare(d, c, 1, d, c with { CollectedUtc = c.CollectedUtc.AddSeconds(1) }, 1).Should().Be(IndexRelationship.IncompleteCatalog);
        IndexCatalogComparison.Compare(d, c, 1, d, c with { CompleteVisibility = false }, 1).Should().Be(IndexRelationship.IncompleteCatalog);
    }
}
