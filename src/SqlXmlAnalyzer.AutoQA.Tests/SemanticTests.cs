using System.Text.Json;
using SqlXmlAnalyzer;
using SqlXmlAnalyzer.UiTests;
using System.Xml.Linq;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class SemanticTests
{
    private static UiExpected Expected => UiExpected.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures/ui-expected.json"));
    private static string FixtureRoot => Path.Combine(AppContext.BaseDirectory, "Fixtures", "Domain");
    private static XElement DeadlockProcess(string id) => SafeXmlHelper.LoadSafe(Path.Combine(FixtureRoot, "deadlock.xdl")).Descendants("process").Single(e => (string?)e.Attribute("id") == id);
    private static XElement PlanNode(string id)
    {
        XNamespace ns = Expected.Plan.Namespace;
        return SafeXmlHelper.LoadSafe(Path.Combine(FixtureRoot, "plan.sqlplan")).Descendants(ns + "StmtSimple").Single(e => (string?)e.Attribute("StatementText") == Expected.Plan.Sql).Descendants(ns + "RelOp").Single(e => (string?)e.Attribute("NodeId") == id);
    }
    private static string ProcessSource(string id) => Path.Combine(FixtureRoot, "deadlock.xdl") + " · 死锁事件 1\n" + Expected.Process(id).Identity + " · inputbuf\n事件 1 · " + Expected.Process(id).Path + "/inputbuf[1] · XML 行 7，列 8";
    private static string PlanSource(string node = "1") => "来源：" + Path.Combine(FixtureRoot, "plan.sqlplan") + "；采集时间：未采集\n\nXML：" + Expected.Plan.NodePath(node) + "；行：12；列：1\nsession-document/B1/S1/Q1/N" + node + "/O" + (node == "0" ? "1" : "2");

    [Fact]
    public void Locator_ButtonAndChildText_SelectsOnlyButton()
    {
        var actual = SemanticLocator.Unique(new[] { new SemanticCandidate<string>("button", "details", "查看等待者", "Button", true), new("text", "details", "查看等待者", "Text", false) }, "details", "查看等待者", "Button");
        Assert.Equal("button", actual);
    }
    [Fact]
    public void Locator_OutsideContainerCannotSupplyTarget()
        => Assert.Throws<ProbeIssue>(() => SemanticLocator.Unique(new[] { new SemanticCandidate<string>("outside", "other", "查看等待者", "Button", true) }, "details", "查看等待者", "Button"));
    [Fact]
    public void Locator_TwoValidButtonsReportsBothCandidates()
    {
        var error = Assert.Throws<ProbeIssue>(() => SemanticLocator.Unique(new[] { new SemanticCandidate<string>("one", "details", "查看等待者", "Button", true), new("two", "details", "查看等待者", "Button", true) }, "details", "查看等待者", "Button"));
        Assert.Contains("actual 2", error.Message); Assert.Contains("candidates=", error.Message);
    }
    [Fact]
    public void Locator_NoTargetFails() => Assert.Throws<ProbeIssue>(() => SemanticLocator.Unique(Array.Empty<SemanticCandidate<string>>(), "details", "查看等待者", "Button"));
    [Fact]
    public void Loading_AbsentElementStaysPendingThenReacquiresCurrentElement()
    {
        Assert.Null(SemanticLocator.DuringLoad(Array.Empty<SemanticCandidate<string>>(), "main", "PlanWorkspace", "Custom"));
        Assert.Null(SemanticLocator.DuringLoad(Array.Empty<SemanticCandidate<string>>(), "main", "PlanWorkspace", "Custom"));
        Assert.Equal("fresh", SemanticLocator.DuringLoad(new[] { new SemanticCandidate<string>("fresh", "main", "PlanWorkspace", "Custom", true) }, "main", "PlanWorkspace", "Custom"));
    }
    [Fact]
    public void Loading_AmbiguityStillFailsImmediately()
        => Assert.Throws<ProbeIssue>(() => SemanticLocator.DuringLoad(new[] { new SemanticCandidate<string>("one", "main", "PlanWorkspace", "Custom", true), new("two", "main", "PlanWorkspace", "Custom", true) }, "main", "PlanWorkspace", "Custom"));
    [Fact]
    public void Loading_UnsupportedPatternDoesNotBecomePending()
        => Assert.Throws<ProbeIssue>(() => SemanticLocator.DuringLoad(new[] { new SemanticCandidate<string>("one", "main", "PlanWorkspace", "Custom", false) }, "main", "PlanWorkspace", "Custom"));
    [Fact]
    public void Loading_PermissionExceptionIsNotConvertedToPending()
    {
        IEnumerable<SemanticCandidate<string>> Denied() { yield return throwDenied(); }
        SemanticCandidate<string> throwDenied() => throw new UnauthorizedAccessException("denied");
        Assert.Throws<UnauthorizedAccessException>(() => SemanticLocator.DuringLoad(Denied(), "main", "PlanWorkspace", "Custom"));
    }
    [Fact]
    public void Locator_ProcessListUsesActualSavedUiaControlType()
    {
        // Only the non-sensitive control identity and type are taken from the
        // historical UIA capture; the unfiltered desktop capture stays local.
        string file = Path.Combine(AppContext.BaseDirectory, "Fixtures", "deadlock-processes-observed-control.json");
        using var document = JsonDocument.Parse(File.ReadAllText(file));
        string id = document.RootElement.GetProperty("AutomationId").GetString()!;
        Assert.Equal("DeadlockProcessesList", id);
        Assert.Equal(document.RootElement.GetProperty("Type").GetString(), SemanticWorkflow.RowContainerType(id).ToString());
    }
    [Theory]
    [InlineData(null, true)] [InlineData(42, null)] [InlineData(42, false)] [InlineData(43, true)]
    public void Readiness_MissingOrWrongRequiredMetadataBlocks(int? pid, bool? enabled)
        => Assert.Throws<ProbeIssue>(() => SemanticLocator.Ready(pid, 42, enabled, null));
    [Fact]
    public void Readiness_UnknownVisibilityIsNotVisibilityEvidence() => SemanticLocator.Ready(42, 42, true, null);
    [Fact]
    public void OptionalMetadata_DoesNotSwallowPermissionErrors()
        => Assert.Throws<UnauthorizedAccessException>(() => SemanticWorkflow.ObserveOptional(() => throw new UnauthorizedAccessException("denied")));

    [Fact]
    public void Fixtures_ManuallySpecifiedFactsMatchUnchangedFrozenXml()
    {
        foreach (var f in Expected.FixtureHashes) Validation.RequireHash(Path.Combine(FixtureRoot, f.Key), f.Value);
        foreach (var p in Expected.Processes) SemanticAssertions.ProcessXml(DeadlockProcess(p.Id).ToString(), p);
        var relation = SafeXmlHelper.LoadSafe(Path.Combine(FixtureRoot, "deadlock.xdl")).Descendants("exchangeEvent").Single();
        SemanticAssertions.RelationXml(relation.ToString(), Expected.Relation);
        SemanticAssertions.PlanXml(PlanNode("0").ToString(), Expected.Plan, "0"); SemanticAssertions.PlanXml(PlanNode("1").ToString(), Expected.Plan, "1");
    }
    [Fact]
    public void Source_OldContainsLetterACheckWouldAcceptWrongProcess()
    {
        string source = ProcessSource("b"); Assert.Contains("a", source);
        Assert.Throws<ProbeIssue>(() => SemanticAssertions.ProcessSource(source, Path.Combine(FixtureRoot, "deadlock.xdl"), 1, Expected.Process("a"), false));
    }
    [Fact]
    public void Source_CorrectProcessAndPathPass()
        => SemanticAssertions.ProcessSource(ProcessSource("a"), Path.Combine(FixtureRoot, "deadlock.xdl"), 1, Expected.Process("a"), false);
    [Theory]
    [InlineData("deadlock.xdl", "old-deadlock.xdl")]
    [InlineData("死锁事件 1", "死锁事件 2")]
    [InlineData("process[1]", "process[2]")]
    [InlineData("inputbuf", "executionStack")]
    public void Source_StaleOrWrongContextFails(string oldText, string replacement)
        => Assert.Throws<ProbeIssue>(() => SemanticAssertions.ProcessSource(ProcessSource("a").Replace(oldText, replacement), Path.Combine(FixtureRoot, "deadlock.xdl"), 1, Expected.Process("a"), false));
    [Fact]
    public void Process_SameSqlDoesNotProveIdentity()
    {
        Assert.Equal(DeadlockProcess("a").Element("inputbuf")!.Value, DeadlockProcess("b").Element("inputbuf")!.Value);
        Assert.Throws<ProbeIssue>(() => SemanticAssertions.ProcessXml(DeadlockProcess("b").ToString(), Expected.Process("a")));
    }
    [Fact]
    public void Relation_ReversedEndpointsFail()
    {
        var e = SafeXmlHelper.LoadSafe(Path.Combine(FixtureRoot, "deadlock.xdl")).Descendants("exchangeEvent").Single();
        e.Element("owner-list")!.Element("owner")!.SetAttributeValue("id", "a");
        e.Element("waiter-list")!.Element("waiter")!.SetAttributeValue("id", "b");
        Assert.Throws<ProbeIssue>(() => SemanticAssertions.RelationXml(e.ToString(), Expected.Relation));
    }
    [Fact]
    public void Relation_MissingObjectUsesExistingPresentationMarkerWithoutInventingModes()
    {
        string actual = "等待依赖（EdgeId） · opaque-id\n等待：SPID 51 · ECID 0 · 进程 ID a\n持有：SPID 51 · ECID 1 · 进程 ID b\n请求 未采集 / 持有 未采集\n(未知) · 原始 ID exchange-ab · 资源 ID opaque-resource";
        SemanticAssertions.RelationText(actual, Expected);
        Assert.Throws<ProbeIssue>(() => SemanticAssertions.RelationText(actual.Replace("请求 未采集", "请求 X"), Expected));
    }
    [Fact]
    public void PlanSource_ExactFullIdentityPasses() => Assert.Equal("session-document", SemanticAssertions.PlanSource(PlanSource(), Path.Combine(FixtureRoot, "plan.sqlplan"), Expected.Plan, "1"));
    [Theory]
    [InlineData("/S1/", "/S2/")]
    [InlineData("/Q1/", "/Q2/")]
    [InlineData("StmtSimple[1]", "StmtSimple[2]")]
    [InlineData("/B1/", "/B2/")]
    [InlineData("/O2", "/O1")]
    public void PlanSource_RepeatedNodeIdDoesNotOverrideFullContext(string oldText, string replacement)
        => Assert.Throws<ProbeIssue>(() => SemanticAssertions.PlanSource(PlanSource().Replace(oldText, replacement), Path.Combine(FixtureRoot, "plan.sqlplan"), Expected.Plan, "1"));
    [Fact]
    public void PlanSource_StaleDocumentFails() => Assert.Throws<ProbeIssue>(() => SemanticAssertions.PlanSource(PlanSource(), Path.Combine(FixtureRoot, "plan.sqlplan"), Expected.Plan, "1", "other-document"));
    [Theory]
    [InlineData("ActualRows", "99")]
    [InlineData("ActualExecutions", null)]
    public void PlanXml_WrongOrMissingCountersFail(string name, string? replacement)
    {
        var e = PlanNode("1"); XNamespace ns = Expected.Plan.Namespace;
        e.Descendants(ns + "RunTimeCountersPerThread").Single().SetAttributeValue(name, replacement);
        Assert.Throws<ProbeIssue>(() => SemanticAssertions.PlanXml(e.ToString(), Expected.Plan, "1"));
    }
    [Theory]
    [InlineData("SELECT synthetic ")]
    [InlineData("select synthetic")]
    [InlineData("SELECT  synthetic")]
    [InlineData("SELECT synthetic;--different")]
    public void Sql_DoesNotNormalizeSemanticDifferences(string actual) => Assert.Throws<ProbeIssue>(() => SemanticAssertions.Sql(actual, "SELECT synthetic"));
    [Fact]
    public void Sql_OnlyLineEndingsNormalize() => SemanticAssertions.Sql("SELECT\r\nsynthetic\r", "SELECT\nsynthetic\n");
    [Fact]
    public void SemanticOnly_ParsingOptInAndCaptureDispatch()
    {
        Assert.False(Options.Parse(["--mode", "UiaSemantic"]).SemanticOnly);
        Assert.True(Options.Parse(["--mode", "UiaSemantic", "--semantic-only"]).SemanticOnly);
        Assert.Throws<ArgumentException>(() => Options.Parse(["--semantic-only"]));
        EvidenceBundle.CaptureIfRequired(true, () => throw new InvalidOperationException("forbidden capture"));
        int calls = 0; EvidenceBundle.CaptureIfRequired(false, () => calls++); Assert.Equal(1, calls);
    }
    [Theory]
    [InlineData("UIA-Deadlock", null, 0)]
    [InlineData("UIA-Plan", null, 0)]
    [InlineData("UIA-Deadlock", "WaiterNavigation", 4)]
    [InlineData("UIA-Plan", "OperatorSelection", 4)]
    [InlineData("UIA-Plan", "SourceIdentity", 4)]
    [InlineData("unknown", null, 4)]
    public void FunctionalResult_RequiresCaseSpecificCompleteEvidence(string caseId, string? missing, int exit)
    {
        WithBundle(caseId, bundle =>
        {
            foreach (string id in EvidenceBundle.FunctionalRequired(caseId).Concat(new[] { "PayloadBefore", "PayloadAfter", "Cleanup" }).Where(id => id != missing)) bundle.Add(id, "PASS", "NONE", "tool substitute", "tool substitute");
            Assert.Equal(exit, bundle.Finish()); Assert.Equal("NO", bundle.Result.ReadyForM1Ui); Assert.Equal("NOT_RUN", bundle.Result.VisualEvidence);
            Assert.All(bundle.Result.Steps.Where(s => EvidenceBundle.ExcludedSemanticOnly.Contains(s.Step)), s => Assert.Equal("NOT_RUN", s.Outcome));
        });
    }
    [Theory]
    [InlineData("Cleanup")] [InlineData("PayloadAfter")] [InlineData("Watchdog")] [InlineData("WindowFrameCapture")]
    public void IntegrityOrExcludedApiViolationCannotReturnPass(string failure)
    {
        WithBundle("UIA-Deadlock", bundle =>
        {
            foreach (string id in EvidenceBundle.FunctionalRequired("UIA-Deadlock").Concat(new[] { "PayloadBefore", "PayloadAfter", "Cleanup" })) bundle.Add(id, "PASS", "NONE", "tool substitute", "tool substitute");
            bundle.Add(failure, "FAIL", "HARNESS_DEFECT", "no failure", "synthetic failure"); Assert.Equal(2, bundle.Finish());
        });
    }
    private static void WithBundle(string caseId, Action<EvidenceBundle> action)
    {
        string parent = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer.AutoQA.SemanticTests");
        string dir = Path.Combine(parent, Guid.NewGuid().ToString("N"));
        try { action(new EvidenceBundle(dir, new RunResult { RunId = Path.GetFileName(dir), CaseId = caseId, Mode = "UiaSemantic", InteractionMode = "UIA_SEMANTIC", SemanticOnly = true })); }
        finally { if (Directory.Exists(dir) && Path.GetFullPath(dir).StartsWith(Path.GetFullPath(parent) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) Directory.Delete(dir, true); }
    }
}
