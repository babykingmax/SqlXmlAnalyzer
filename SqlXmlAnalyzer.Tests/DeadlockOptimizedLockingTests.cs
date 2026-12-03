using System.Xml.Linq;
using System.Text;
using System.IO;
using System.Collections;
using FluentAssertions;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Reporting;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;
using SqlXmlAnalyzer.Tests.Utilities;

namespace SqlXmlAnalyzer.Tests;

public sealed class DeadlockOptimizedLockingTests
{
    private static XDocument Document() => SafeXmlHelper.ParseSafe(
        EmbeddedResourceHelper.GetResourceContent("deadlock_xactlock_2025.xdl"));

    private static LaqDatabaseEvidence Enabled => new("23", true, true, true, true);

    [Fact]
    public void XactLock_UsesOuterTidForCycleAndInnerKeyForObjectEvidence()
    {
        var result = new DeadlockAnalysisService().Analyze(Document());

        result.Graph.Edges.Should().HaveCount(2);
        result.Graph.CycleAnalysis.ProcessIds.Should().BeEquivalentTo("processA", "processB");
        result.Resources.Should().OnlyContain(resource => resource.LockType == "xactlock"
            && resource.ObjectName == "Demo.dbo.t2" && resource.IndexName == "PK_t2"
            && resource.Hobtid == "72057594049593344" && resource.UnderlyingResources.Count == 1);
        result.Resources[0].XdesIdLow.Should().Be("2476");
        result.Resources[0].UnderlyingResources[0].LockType.Should().Be("keylock");
        result.Patterns.Should().Contain(pattern => pattern.RuleId == "RULE_DEADLOCK_XACT")
            .And.Contain(pattern => pattern.RuleId == "RULE_DEADLOCK_LAQ");
        result.LaqAssessments.Should().OnlyContain(item => item.Status == LaqStatementStatus.Unknown);
        new DeadlockSelectionDetailService().BuildResourceDetail(result.Resources[0])
            .Should().Contain("事务描述符").And.Contain("底层资源").And.Contain("PK_t2");
    }

    [Fact]
    public void Laq_RequiresMatchingDatabaseEvidenceAndDoesNotClaimExecution()
    {
        var enabled = new DeadlockAnalysisService(laqDatabaseEvidence: [Enabled]).Analyze(Document());
        enabled.LaqAssessments.Should().OnlyContain(item => item.Status == LaqStatementStatus.PossiblyActive
            && item.DatabaseComponentEnabled == true);
        enabled.Patterns.Single(pattern => pattern.RuleId == "RULE_DEADLOCK_LAQ")
            .Description.Should().Contain("未证实实际使用");

        var wrongDatabase = new DeadlockAnalysisService(laqDatabaseEvidence: [Enabled with { Dbid = "24" }]).Analyze(Document());
        wrongDatabase.LaqAssessments.Should().OnlyContain(item => item.Status == LaqStatementStatus.Unknown);

        var disabled = new DeadlockAnalysisService(laqDatabaseEvidence:
            [Enabled with { ReadCommittedSnapshotEnabled = false, ObservedAt = DateTimeOffset.UtcNow }]).Analyze(Document());
        disabled.LaqAssessments.Should().OnlyContain(item => item.Status == LaqStatementStatus.Unknown
            && item.Reasons.Any(reason => reason.Contains("另行采集")));

        var conflictingSnapshot = new DeadlockAnalysisService(laqDatabaseEvidence: [Enabled with { OptimizedLockingEnabled = false }]).Analyze(Document());
        conflictingSnapshot.LaqAssessments.Should().OnlyContain(item => item.Status == LaqStatementStatus.Unknown
            && item.Reasons.Any(reason => reason.Contains("矛盾")));
    }

    [Theory]
    [InlineData("UPDATE dbo.t2 WITH (UPDLOCK) SET b = 1 WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("MERGE dbo.t2 AS t USING dbo.s AS s ON t.a = s.a WHEN MATCHED THEN UPDATE SET b = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE dbo.t2 SET b = 1 OUTPUT inserted.b WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE dbo.t2 SET @v = b WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE dbo.t2 SET b = 1 OUTPUT inserted.b INTO @rows WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE #temp SET b = 1 WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE tempdb.dbo.t2 SET b = 1 WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE t5 SET b = t6.b FROM dbo.t5 AS t5 JOIN dbo.t6 AS t6 WITH (UPDLOCK) ON t5.a = t6.a;", LaqStatementStatus.PossiblyActive)]
    [InlineData("UPDATE t5 SET b = 1 FROM dbo.t5 AS t5 WITH (UPDLOCK) WHERE t5.a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE dbo.t2 SET b = 1 FROM dbo.t2 WITH (UPDLOCK) WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE dbo.t2 SET b = 1 FROM dbo.t2 AS target WITH (UPDLOCK) WHERE target.a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("UPDATE dbo.t2 SET b = 1 FROM dbo.t2 JOIN dbo.t2 AS source WITH (UPDLOCK) ON dbo.t2.a = source.a;", LaqStatementStatus.PossiblyActive)]
    [InlineData("UPDATE dbo.t2 SET b = 1 FROM dbo.s AS t2 WITH (UPDLOCK) JOIN dbo.t2 AS target ON t2.a = target.a;", LaqStatementStatus.PossiblyActive)]
    [InlineData("UPDATE dbo.t2 SET b = 1 FROM t2 WITH (UPDLOCK) WHERE a = 1;", LaqStatementStatus.Unknown)]
    [InlineData("UPDATE t5 SET b = (SELECT MAX(s.b) FROM dbo.src AS t5 WITH (UPDLOCK) JOIN dbo.src AS s ON s.a = t5.a) FROM dbo.t5 AS t5 WHERE t5.a = 1;", LaqStatementStatus.PossiblyActive)]
    [InlineData("INSERT dbo.t2 (a, b) SELECT a, b FROM dbo.t2 WITH (UPDLOCK);", LaqStatementStatus.PossiblyActive)]
    [InlineData("WITH q AS (SELECT a, b FROM dbo.t2 WITH (UPDLOCK)) UPDATE q SET b = 1 WHERE a = 1;", LaqStatementStatus.NotApplicable)]
    [InlineData("WITH q AS (SELECT a, b FROM dbo.t2) UPDATE q SET b = 1 WHERE a = 1;", LaqStatementStatus.PossiblyActive)]
    [InlineData("WITH q AS (SELECT t.a, t.b FROM dbo.t2 AS t JOIN dbo.s AS s ON t.a = s.a) UPDATE q SET b = 1;", LaqStatementStatus.Unknown)]
    [InlineData("WITH q1 AS (SELECT a, b FROM dbo.t2), q2 AS (SELECT a, b FROM q1) UPDATE q2 SET b = 1;", LaqStatementStatus.Unknown)]
    [InlineData("UPDATE dbo.t2 SET b = 1 WHERE a = 1; -- UPDLOCK is only a comment", LaqStatementStatus.PossiblyActive)]
    public void Laq_UsesParsedStatementRatherThanSqlKeywordSubstrings(string sql, LaqStatementStatus expected)
    {
        var document = Document();
        document.Descendants("frame").First().Value = sql;
        var result = new DeadlockAnalysisService(laqDatabaseEvidence: [Enabled]).Analyze(document);
        result.LaqAssessments.Single(item => item.ProcessId == "processA").Status.Should().Be(expected);
    }

    [Fact]
    public void Laq_UsesExplicitTargetDatabaseNameAndRejectsUnmatchedCrossDatabaseEvidence()
    {
        var document = Document();
        XElement process = document.Descendants("process").First();
        process.SetAttributeValue("currentdbname", "DbA");
        process.Element("executionStack")!.Element("frame")!.Value = "UPDATE DbB.dbo.t2 SET b = 1 WHERE a = 1;";
        var currentOnly = new DeadlockAnalysisService(laqDatabaseEvidence:
            [Enabled with { DatabaseName = "DbA" }]).Analyze(document);
        currentOnly.LaqAssessments.Single(item => item.ProcessId == "processA")
            .Status.Should().Be(LaqStatementStatus.Unknown);

        var matched = new DeadlockAnalysisService(laqDatabaseEvidence:
            [Enabled with { DatabaseName = "DbA" }, Enabled with { Dbid = "24", DatabaseName = "DbB" }]).Analyze(document);
        matched.LaqAssessments.Single(item => item.ProcessId == "processA")
            .Should().Match<LaqAssessment>(item => item.Dbid == "24" && item.Status == LaqStatementStatus.PossiblyActive);
    }

    [Fact]
    public void Laq_DoesNotApplyCurrentDatabaseSnapshotWhenResourceDatabaseDiffers()
    {
        var document = Document();
        document.Descendants("xactlock").First().SetAttributeValue("dbid", "24");
        var result = new DeadlockAnalysisService(laqDatabaseEvidence: [Enabled]).Analyze(document);
        result.LaqAssessments.Single(item => item.ProcessId == "processA")
            .Status.Should().Be(LaqStatementStatus.Unknown);
    }

    [Fact]
    public void Laq_DoesNotInferMissingCurrentDatabaseFromAnUnrelatedWaitResource()
    {
        var document = Document();
        document.Descendants("process").First().Attribute("currentdb")!.Remove();
        var result = new DeadlockAnalysisService(laqDatabaseEvidence: [Enabled]).Analyze(document);
        result.LaqAssessments.Single(item => item.ProcessId == "processA")
            .Status.Should().Be(LaqStatementStatus.Unknown);
    }

    [Fact]
    public void Laq_RespectsIsolationAndTreatsInputbufAsInsufficientForPositiveClaim()
    {
        var document = Document();
        document.Descendants("process").First().SetAttributeValue("isolationlevel", "serializable (4)");
        document.Descendants("executionStack").Last().Remove();
        var result = new DeadlockAnalysisService(laqDatabaseEvidence: [Enabled]).Analyze(document);
        result.LaqAssessments.Single(item => item.ProcessId == "processA").Status.Should().Be(LaqStatementStatus.NotApplicable);
        result.LaqAssessments.Single(item => item.ProcessId == "processB").Status.Should().Be(LaqStatementStatus.Unknown);
    }

    [Fact]
    public void XactLockStructure_GroupsEquivalentTransactionsWithoutUsingTransientXdesIds()
    {
        var first = InputRecognitionService.Recognize(Document()).Deadlocks.Single();
        var nextDocument = Document();
        foreach (var resource in nextDocument.Descendants("xactlock"))
            resource.SetAttributeValue("xdesIdLow", int.Parse(resource.Attribute("xdesIdLow")!.Value) + 100);
        var second = InputRecognitionService.Recognize(nextDocument).Deadlocks.Single();

        var firstKey = XelStructureKey.Create(first, "first", default).Key;
        var secondKey = XelStructureKey.Create(second, "second", default).Key;
        firstKey.Should().StartWith("structure-v2:").And.Be(secondKey);
    }

    [Fact]
    public void XactLockStructure_IsolatesUnrecognizedWrapperMetadata()
    {
        var document = Document();
        document.Descendants("UnderlyingResource").First().SetAttributeValue("newField", "different");
        var selected = InputRecognitionService.Recognize(document).Deadlocks.Single();
        XelStructureKey.Create(selected, "wrapper-attribute", default).Key.Should().Be("isolated:wrapper-attribute");

        document = Document();
        document.Descendants("UnderlyingResource").First().AddFirst(new XText("unrecognized"));
        selected = InputRecognitionService.Recognize(document).Deadlocks.Single();
        XelStructureKey.Create(selected, "wrapper-text", default).Key.Should().Be("isolated:wrapper-text");
    }

    [Fact]
    public void XactLockStructure_IsolatesUnrecognizedUnderlyingLockContent()
    {
        Action<XElement>[] addContent =
        [
            item => item.Add(new XText("unexpected")),
            item => item.Add(new XComment("unexpected")),
            item => item.Add(new XProcessingInstruction("unexpected", "value"))
        ];
        for (int index = 0; index < addContent.Length; index++)
        {
            var document = Document();
            addContent[index](document.Descendants("UnderlyingResource").First().Elements().Single());
            var selected = InputRecognitionService.Recognize(document).Deadlocks.Single();
            string key = "underlying-content-" + index;
            XelStructureKey.Create(selected, key, default).Key.Should().Be("isolated:" + key);
        }
    }

    [Fact]
    public void XactLock_MultipleUnderlyingTargetsRemainDistinctWithoutInventingOneIndex()
    {
        var document = Document();
        var wrapper = document.Descendants("UnderlyingResource").First();
        wrapper.Add(new XElement("ridlock", new XAttribute("dbid", "23"),
            new XAttribute("objectname", "Demo.dbo.Other"), new XAttribute("fileid", "1")));
        var result = new DeadlockAnalysisService().Analyze(document);

        result.Resources[0].UnderlyingResources.Should().HaveCount(2);
        result.Resources[0].ObjectName.Should().Be("(未知)");
        result.Resources[0].IndexName.Should().BeEmpty();
        result.Graph.Edges.Should().HaveCount(2);
    }

    [Fact]
    public void XactLock_RedactedReportAcceptsKnownUnderlyingResourceStructure()
    {
        var input = InputRecognitionService.Recognize(Document());
        var selected = input.Deadlocks.Single();
        var analysis = new DeadlockAnalysisService().Analyze(selected.Document);
        var report = DiagnosticReportFactory.Deadlock(selected, analysis, input.Envelope);

        var preview = new ReportRedactionService().Preview(report);
        preview.CanExport.Should().BeTrue(preview.Summary);
    }

    [Fact]
    public void LegacyKeyLockWithoutDatabaseEvidence_DoesNotGainLaqDiagnosis()
    {
        var legacy = SafeXmlHelper.ParseSafe(EmbeddedResourceHelper.GetResourceContent("deadlock_bookmark_lookup.xdl"));
        var result = new DeadlockAnalysisService().Analyze(legacy);
        result.LaqAssessments.Should().BeEmpty();
        result.Patterns.Should().NotContain(pattern => pattern.RuleId == "RULE_DEADLOCK_LAQ"
            || pattern.RuleId == "RULE_DEADLOCK_XACT");
    }

    [Fact]
    public void ImportedDatabaseSnapshot_ReassessesCurrentDesktopEventAndReport()
    {
        byte[] json = Encoding.UTF8.GetBytes("""
            [{"database_id":23,"name":"Demo","is_accelerated_database_recovery_on":1,"is_optimized_locking_on":1,
              "is_read_committed_snapshot_on":1,"laq_component_enabled":true,"observed_at":"2026-09-24T00:00:00Z"}]
            """);
        var snapshot = LaqDatabaseEvidenceReader.Parse(json);
        snapshot.Single().DatabaseName.Should().Be("Demo");
        var input = InputRecognitionService.Recognize(Document());
        var selected = input.Deadlocks.Single();
        var vm = new DeadlockWorkspaceViewModel();
        vm.Begin(input, selected);
        vm.Complete(selected.Document, new DeadlockAnalysisService().Analyze(selected.Document)).Should().BeTrue();

        var updated = vm.ApplyLaqDatabaseEvidence(snapshot);

        updated.LaqAssessments.Should().OnlyContain(item => item.Status == LaqStatementStatus.PossiblyActive);
        vm.Status.Should().Contain("配置快照");
        vm.CreateReport().Facts.Should().Contain(field => field.Name.Contains("LAQ/Status")
            && field.Value == nameof(LaqStatementStatus.PossiblyActive));
    }

    [Fact]
    public void UnexpectedEvidenceFailure_CapturesMinidumpAndRethrows()
    {
        string directory = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-LaqCrash-" + Guid.NewGuid().ToString("N"));
        try
        {
            var reporter = new UnexpectedErrorReporter(new WindowsMiniDumpWriter(), directory);
            Action analyze = () => new DeadlockAnalysisService(unexpectedErrors: reporter,
                laqDatabaseEvidence: new ThrowingEvidenceList()).Analyze(Document());

            analyze.Should().Throw<InvalidOperationException>();
            string dump = Directory.GetFiles(directory, "process.dmp", SearchOption.AllDirectories).Single();
            using var reader = new BinaryReader(File.OpenRead(dump));
            reader.ReadUInt32().Should().Be(0x504D444D);
            Directory.GetFiles(directory, "exception.json", SearchOption.AllDirectories).Should().ContainSingle();
        }
        finally { if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }

    private sealed class ThrowingEvidenceList : IReadOnlyList<LaqDatabaseEvidence>
    {
        public int Count => 1;
        public LaqDatabaseEvidence this[int index] => throw new NotSupportedException();
        public IEnumerator<LaqDatabaseEvidence> GetEnumerator() => throw new InvalidOperationException("synthetic evidence failure");
        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }

    [Theory]
    [InlineData("[{\"database_id\":23,\"is_optimized_locking_on\":2}]")]
    [InlineData("[{\"database_id\":23,\"is_optimized_locking_on\":1},{\"database_id\":23,\"is_optimized_locking_on\":0}]")]
    [InlineData("[{\"database_id\":23,\"is_optimized_locking_on\":1,\"observed_at\":\"2026-09-24T00:00:00\"}]")]
    [InlineData("[{\"database_id\":23,\"name\":42,\"is_optimized_locking_on\":1}]")]
    [InlineData("[{\"database_id\":23,\"name\":\"\",\"is_optimized_locking_on\":1}]")]
    public void DatabaseSnapshot_InvalidFlagsOrDuplicateDatabase_AreRejected(string json)
    {
        Action parse = () => LaqDatabaseEvidenceReader.Parse(Encoding.UTF8.GetBytes(json));
        parse.Should().Throw<InvalidDataException>();
    }
}
