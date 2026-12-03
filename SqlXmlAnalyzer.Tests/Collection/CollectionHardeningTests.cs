using System.IO;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Services;
using SqlXmlAnalyzer.ViewModels;

namespace SqlXmlAnalyzer.Tests.Collection;

public class CollectionHardeningTests
{
    private static async Task<EvidenceCapture> Capture() => await new SqlServerEvidenceCollector(new EvidenceCollectorTests.FakeSession())
        .CollectAsync(EvidenceCollectorTests.Connection, EvidenceCollectorTests.Request, default);

    private static CatalogSnapshot Catalog(IReadOnlyList<EvidenceRow> rows) =>
        new(DateTimeOffset.UtcNow, "dbo", "T", 1, false, rows, [], [], []);

    [Fact]
    public async Task Archive_RejectsSparseForeignFieldsBeforeUiExpansion()
    {
        var capture = (await Capture()) with
        {
            Catalog = Catalog(Enumerable.Range(0, 10000).Select(i => EvidenceRow.From(("field_" + i, i))).ToArray())
        };
        var bytes = EvidenceArchive.Encode(capture);
        bytes.Length.Should().BeLessThan(1024 * 1024);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sqlevidence");
        try
        {
            await File.WriteAllBytesAsync(path, bytes); // Correct checksum; structural validation must still reject it.
            await FluentActions.Awaiting(() => EvidenceArchive.LoadAsync(path)).Should().ThrowAsync<InvalidDataException>();
            var model = new DatabaseEvidenceViewModel();
            var previous = await Capture(); model.Publish(previous);
            await model.ImportAsync(path);
            model.Capture.Should().BeSameAs(previous);
            model.IsBusy.Should().BeFalse();
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Publish_RejectsInvalidCatalogBeforeReplacingCurrentEvidence()
    {
        var model = new DatabaseEvidenceViewModel();
        var original = await Capture(); model.Publish(original);
        var oldTable = model.Columns;
        FluentActions.Invoking(() => model.Publish(original with { Catalog = Catalog([EvidenceRow.From(("foreign", 1))]) }))
            .Should().Throw<InvalidDataException>();
        model.Capture.Should().BeSameAs(original);
        model.Columns.Should().BeSameAs(oldTable);
    }

    [Fact]
    public async Task Archive_EnforcesRowBudgetAcrossAllCatalogSections()
    {
        var row = EvidenceRow.From(("column_id", 1));
        var capture = (await Capture()) with
        {
            Request = EvidenceCollectorTests.Request with { MaxRows = 3 },
            Catalog = Catalog([row, row]) with { Indexes = [row, row] }
        };
        FluentActions.Invoking(() => EvidenceArchive.Validate(capture)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Archive_RejectsNestedCatalogValues()
    {
        var capture = (await Capture()) with { Catalog = Catalog([EvidenceRow.From(("name", new[] { "nested" }))]) };
        FluentActions.Invoking(() => EvidenceArchive.Validate(capture)).Should().Throw<InvalidDataException>();
    }

    [Theory]
    [InlineData("name", 42)]
    [InlineData("column_id", "not-a-number")]
    [InlineData("column_id", 1.5)]
    [InlineData("is_nullable", 2)]
    public async Task Archive_RejectsWrongScalarTypes(string field, object value)
    {
        var capture = (await Capture()) with { Catalog = Catalog([EvidenceRow.From((field, value))]) };
        FluentActions.Invoking(() => EvidenceArchive.Validate(capture)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Archive_PreflightRejectsRowsBeyondAbsoluteLimit()
    {
        var capture = (await Capture()) with
        {
            Catalog = Catalog(Enumerable.Repeat(EvidenceRow.From(("column_id", 1)), EvidenceCatalogContract.MaximumRows + 1).ToArray())
        };
        var payload = System.Text.Json.JsonSerializer.SerializeToElement(capture);
        FluentActions.Invoking(() => EvidenceCatalogContract.ValidateJson(payload, default)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public void Archive_PreflightRejectsDuplicateDictionaryFields()
    {
        using var document = System.Text.Json.JsonDocument.Parse("""
            {"Catalog":{"Columns":[{"Values":{"column_id":1,"column_id":2}}],"Indexes":[],"Statistics":[],"Histogram":[]}}
            """);
        FluentActions.Invoking(() => EvidenceCatalogContract.ValidateJson(document.RootElement, default)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Archive_ValidPartialCatalogRoundTripsWithoutDroppingFields()
    {
        var capture = (await Capture()) with { Catalog = Catalog([EvidenceRow.From(("column_id", 1), ("name", "Id"), ("is_nullable", false))]) };
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sqlevidence");
        try
        {
            await EvidenceArchive.SaveAsync(path, capture);
            var restored = await EvidenceArchive.LoadAsync(path);
            System.Text.Json.JsonSerializer.Serialize(restored).Should().Be(System.Text.Json.JsonSerializer.Serialize(capture));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task Archive_RejectsOversizedCatalogText()
    {
        var capture = (await Capture()) with { Catalog = Catalog([EvidenceRow.From(("name", new string('x', EvidenceCatalogContract.MaximumTextLength + 1)))]) };
        FluentActions.Invoking(() => EvidenceArchive.Validate(capture)).Should().Throw<InvalidDataException>();
    }

    [Fact]
    public async Task Archive_CatalogValidationHonorsCancellation()
    {
        var capture = (await Capture()) with { Catalog = Catalog([EvidenceRow.From(("column_id", 1))]) };
        FluentActions.Invoking(() => EvidenceArchive.Validate(capture, new CancellationToken(true))).Should().Throw<OperationCanceledException>();
    }

    [Fact]
    public async Task Publish_UsesStableBoundedTablesAndPreservesNullCells()
    {
        var capture = (await Capture()) with { Catalog = Catalog([EvidenceRow.From(("column_id", 1), ("name", "Id")), EvidenceRow.From(("column_id", 2))]) };
        var model = new DatabaseEvidenceViewModel(); model.Publish(capture);
        var table = model.Columns;
        model.Columns.Should().BeSameAs(table);
        table.Table!.Columns.Count.Should().Be(EvidenceCatalogContract.GetFields(CatalogSection.Columns).Count);
        table[0]["name"].Should().Be("Id");
        table[1]["name"].Should().Be(DBNull.Value);
        model.Publish(capture with { Catalog = null });
        model.Columns.Count.Should().Be(0);
    }

    [Theory]
    [InlineData(0, 21, EvidenceAvailability.Missing, CaptureStatus.Partial)]
    [InlineData(1, 21, EvidenceAvailability.Available, CaptureStatus.Partial)]
    [InlineData(20, 21, EvidenceAvailability.Available, CaptureStatus.Partial)]
    [InlineData(1, 1, EvidenceAvailability.Available, CaptureStatus.Completed)]
    public async Task Collect_CacheBudgetDoesNotOverrideActualAvailability(int validPlans, int rowCount, EvidenceAvailability availability, CaptureStatus status)
    {
        var fake = new EvidenceCollectorTests.FakeSession
        {
            Enabled = true,
            Handler = (query, _) => query == EvidenceQuery.RecentPlans
                ? Enumerable.Range(0, rowCount).Select(i => EvidenceRow.From(("plan_handle", "0x" + i),
                    ("query_plan", i < validPlans ? "<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan'/>" : null))).ToArray()
                : null
        };
        var capture = await new SqlServerEvidenceCollector(fake).CollectAsync(EvidenceCollectorTests.Connection,
            EvidenceCollectorTests.Request with { History = false }, default);
        capture.Plans.Should().HaveCount(validPlans);
        capture.Capabilities.Single(c => c.Feature == "RecentPlans").Availability.Should().Be(availability);
        capture.Status.Should().Be(status);
        if (rowCount > 20) capture.Notices.Should().Contain(n => n.Contains("缓存条目预算"));
    }

    [Theory]
    [InlineData("QueryStoreCompiledPlan", "SELECT original")]
    [InlineData("LastActualPlanCache", null)]
    public void CollectedSnapshot_PopulatesMetricsAndSqlFromXml(string source, string? sql)
    {
        const string xml = """
            <ShowPlanXML xmlns="http://schemas.microsoft.com/sqlserver/2004/07/showplan">
              <BatchSequence><Batch><Statements><StmtSimple StatementText="SELECT actual">
                <QueryPlan><MissingIndexes><MissingIndexGroup><MissingIndex /></MissingIndexGroup></MissingIndexes>
                  <RelOp NodeId="0" EstimatedTotalSubtreeCost="12.5"><RelOp NodeId="1" /></RelOp>
                </QueryPlan>
              </StmtSimple></Statements></Batch></BatchSequence>
            </ShowPlanXML>
            """;
        var plan = new CapturedPlan("plan", 1, 2, source, DateTimeOffset.UtcNow, xml, sql);
        var document = SafeXmlHelper.ParseSafe(xml);
        var snapshot = CollectedPlanSnapshotFactory.Create(plan, document, "database evidence", 1);
        snapshot.TotalCost.Should().Be(12.5);
        snapshot.OperatorCount.Should().Be(2);
        snapshot.MissingIndexCount.Should().Be(1);
        snapshot.StatementText.Should().Be("SELECT actual");
        snapshot.Title.Should().Be("database evidence");
        snapshot.CaptureTime.Should().Be(plan.CollectedUtc.UtcDateTime);
        snapshot.FilePath.Should().BeEmpty();
        snapshot.Document.Should().NotBeSameAs(document);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pesession");
        try
        {
            var service = new SqlXmlAnalyzer.Core.Services.TuningSessionService();
            service.Save(path, [snapshot], snapshot, null);
            var restored = service.Load(path).Snapshots.Single();
            restored.OperatorCount.Should().Be(2);
            restored.MissingIndexCount.Should().Be(1);
            restored.TotalCost.Should().Be(12.5);
        }
        finally { File.Delete(path); }
    }
}
