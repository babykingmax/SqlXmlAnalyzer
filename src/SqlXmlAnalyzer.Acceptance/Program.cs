using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using SqlXmlAnalyzer;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Acceptance;

public static class Program
{
    public static int Main(string[] args)
    {
        if (args.Length != 4 || args[0] != "--app-root" || args[2] != "--artifacts")
        { Console.WriteLine("--app-root <frozen app directory> --artifacts <new result parent>; domain assertions only, no desktop/SQL execution/AI"); return 2; }
        string app = Path.GetFullPath(args[1]);
        AssemblyLoadContext.Default.Resolving += (_, name) => File.Exists(Path.Combine(app, name.Name + ".dll"))
            ? AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.Combine(app, name.Name + ".dll")) : null;
        return DomainRun.Run(app, Path.GetFullPath(args[3]));
    }
}

public static class DomainRun
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly List<object> Results = [];
    private static JsonElement Expected;
    private static string Output = "", Case = "", Layer = "";
    private static int Failures;
    private static XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
    private static string Hash(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
    private static void Write(string name, object value) => File.WriteAllText(Path.Combine(Output, name), JsonSerializer.Serialize(value, Json));

    [MethodImpl(MethodImplOptions.NoInlining)]
    public static int Run(string app, string artifacts)
    {
        string runId = DateTime.UtcNow.ToString("yyyyMMddTHHmmssfffZ") + "-" + Guid.NewGuid().ToString("N")[..8];
        Output = Path.Combine(artifacts, runId); Directory.CreateDirectory(Output);
        Environment.SetEnvironmentVariable("SQLXMLANALYZER_DATA_ROOT", Path.Combine(Output, "app-state"));
        Directory.CreateDirectory(Path.Combine(Output, "app-state"));
        using var expectedDoc = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/expected.json")));
        Expected = expectedDoc.RootElement.GetProperty("expected");
        var watch = Stopwatch.StartNew();
        try
        {
            VerifyPayload(app);
            VerifyPayload(AppContext.BaseDirectory);
            if (Hash(typeof(DeadlockAnalysisService).Assembly.Location) != Hash(Path.Combine(app, "SqlXmlAnalyzer.Core.dll")))
                throw new InvalidDataException("Loaded Core differs from frozen application");
            Write("manifest.json", new { RunId = runId, AppRoot = app, AppManifestSHA256 = Hash(app.TrimEnd(Path.DirectorySeparatorChar) + ".manifest.json"),
                LoadedCore = typeof(DeadlockAnalysisService).Assembly.Location, CoreSHA256 = Hash(typeof(DeadlockAnalysisService).Assembly.Location),
                RunnerSHA256 = Hash(Assembly.GetExecutingAssembly().Location), ExpectedSHA256 = Hash(Path.Combine(AppContext.BaseDirectory, "Fixtures/expected.json")),
                FixturesSHA256 = Hash(Path.Combine(AppContext.BaseDirectory, "Fixtures/fixtures.json")), AIReviewStatus = "NOT_REQUESTED", SamplesUploaded = false });
            ValidateFixtures();
            Execute("Deadlock.Positive", DeadlockPositive);
            Execute("Deadlock.SourceOrder", DeadlockOrder);
            Execute("Deadlock.MissingEvidence", DeadlockMissing);
            Execute("Deadlock.RangeNegative", DeadlockNegative);
            Execute("Plan.Positive", () => PlanCase(app, "positive"));
            Execute("Plan.Negative", () => PlanCase(app, "negative"));
            Execute("Plan.MissingRuntime", () => PlanCase(app, "missing"));
            Execute("Plan.MissingExecutions", () => PlanCase(app, "executions"));
            VerifyPayload(app); VerifyPayload(AppContext.BaseDirectory);
            Write("payload-after.json", new { Unchanged = true, AppManifestSHA256 = Hash(app.TrimEnd(Path.DirectorySeparatorChar) + ".manifest.json"), TimestampUtc = DateTimeOffset.UtcNow });
        }
        catch (Exception exception) { Failures++; Results.Add(new { CaseId = "Infrastructure", Outcome = "FAIL", Classification = "HARNESS_DEFECT", Actual = exception.ToString() }); }
        var result = new { RunId = runId, DomainOutcome = Failures == 0 ? "PASS" : "FAIL", AssertionRecords = Results.Count, Failed = Failures,
            DurationMs = watch.ElapsedMilliseconds, M1Overall = "INCOMPLETE", DeadlockUi = "NOT_RUN", PlanUi = "NOT_RUN", ReadyForM1Ui = "NO",
            Scope = "Independent XML facts + frozen Core output + explicitly selected rule contracts; no UI, database, complete optimizer analysis or production root-cause claim", AIReviewStatus = "NOT_REQUESTED", Results };
        Write("results.json", result);
        string H(string s) => WebUtility.HtmlEncode(s);
        File.WriteAllText(Path.Combine(Output, "report.html"), "<!doctype html><meta charset='utf-8'><meta http-equiv='Content-Security-Policy' content=\"default-src 'none'; style-src 'unsafe-inline'\"><title>AutoQA M1 domain</title><style>body{font:16px/1.6 Segoe UI;margin:32px;max-width:1100px}pre{white-space:pre-wrap;overflow-wrap:anywhere}</style>" +
            $"<h1>M1 independent domain: {result.DomainOutcome}</h1><p>{H(runId)}</p><p>Deadlock UI / Plan UI: NOT_RUN. M1 overall: INCOMPLETE. No AI review.</p><p><a href='manifest.json'>Frozen identity</a> · <a href='results.json'>All expected / actual assertions</a> · <a href='recommendations.md'>Evidence-based recommendations</a></p><pre>{H(JsonSerializer.Serialize(result, Json))}</pre>");
        File.WriteAllText(Path.Combine(Output, "recommendations.md"), "# Deterministic evidence review — not AI review\n\n" +
            (Failures == 0 ? "No confirmed defect in the assertions executed. This is not complete business/UI acceptance.\n" : "Inspect the exact failed expected/actual records and source locators. Do not alter expected or repair production code automatically.\n") +
            "Native UI import, relationship/statement selection and evidence viewers remain NOT_RUN because the frozen desktop gate is NO. XML fixtures are synthetic; no production root cause or tuning benefit is established.\n");
        Console.WriteLine(Output); Console.WriteLine($"Domain {result.DomainOutcome}: {Results.Count} records, {Failures} failed; UI NOT_RUN");
        return Failures == 0 ? 0 : 2;
    }

    private static void VerifyPayload(string root)
    {
        root = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
        using var manifest = JsonDocument.Parse(File.ReadAllText(root + ".manifest.json"));
        if (!manifest.RootElement.GetProperty("Stable").GetBoolean() ||
            !string.Equals(root, manifest.RootElement.GetProperty("Destination").GetString(), StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Invalid frozen manifest identity");
        var entries = manifest.RootElement.GetProperty("Files").EnumerateArray().ToArray();
        if (entries.Length == 0 || Directory.GetFiles(root, "*", SearchOption.AllDirectories).Length != entries.Length) throw new InvalidDataException("Frozen file count changed");
        foreach (var entry in entries)
        {
            string path = Path.GetFullPath(Path.Combine(root, entry.GetProperty("Path").GetString()!));
            if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || Hash(path) != entry.GetProperty("SHA256").GetString()) throw new InvalidDataException("Frozen payload hash mismatch: " + path);
        }
    }
    private static void ValidateFixtures()
    {
        using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures/fixtures.json")));
        foreach (var entry in manifest.RootElement.GetProperty("fixtures").EnumerateArray())
            if (Hash(Path.Combine(AppContext.BaseDirectory, "Fixtures", entry.GetProperty("path").GetString()!)) != entry.GetProperty("sha256").GetString()) throw new InvalidDataException("Fixture hash mismatch");
    }
    // Independent bounded XML reader: not the parser/rule under test, and never a source of generated expected values.
    private static XDocument Read(string name)
    {
        using var reader = XmlReader.Create(Path.Combine(AppContext.BaseDirectory, "Fixtures", name), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 2_000_000 });
        return XDocument.Load(reader, LoadOptions.SetLineInfo);
    }
    private static void Execute(string id, Action action)
    {
        Case = id;
        try { action(); }
        catch (Exception exception) { Failures++; Results.Add(new { CaseId = id, Outcome = "FAIL", Classification = "UNCONFIRMED", Actual = exception.ToString() }); }
    }
    private static void Check(string id, object? value, string source)
    {
        string expected = Expected.GetProperty(id).GetString()!;
        string actual = Convert.ToString(value, CultureInfo.InvariantCulture) ?? "<null>";
        bool pass = actual == expected;
        if (!pass) Failures++;
        Results.Add(new { CaseId = Case, Assertion = id, Layer, Outcome = pass ? "PASS" : "FAIL", Classification = pass ? "NONE" : "UNCONFIRMED", Expected = expected, Actual = actual, Source = source });
    }
    private static string Join<T>(IEnumerable<T> items) => string.Join("|", items);
    private static string FirstVictim(DeadlockAnalysisOutput d) => d.Processes.FirstOrDefault(p => d.Graph.VictimProcessIds.Contains(p.Id))?.Id ?? "<none>";
    private static void DeadlockPositive()
    {
        var doc = Read("deadlock.xdl"); var root = doc.Root!;
        Layer = "IndependentXml";
        Check("D.processIdentities", Join(root.Element("process-list")!.Elements().Select(p => $"{p.Attribute("id")!.Value}:{p.Attribute("spid")!.Value}:{p.Attribute("ecid")!.Value}")), "/deadlock/process-list/process/@id,@spid,@ecid");
        Check("D.victims", Join(root.Element("victim-list")!.Elements().Select(p => (string)p.Attribute("id")!).Order()), "/deadlock/victim-list/victimProcess/@id");
        Check("D.resourceIds", Join(root.Element("resource-list")!.Elements().Select(r => (string)r.Attribute("id")!)), "/deadlock/resource-list/*/@id");
        var d = new DeadlockAnalysisService().Analyze(doc); Layer = "FrozenCore";
        Check("D.processIdentities", Join(d.Processes.Select(p => $"{p.Id}:{p.Spid}:{p.Ecid}")), "/deadlock/process-list/process");
        Check("D.victims", Join(d.Graph.VictimProcessIds.Order()), "/deadlock/victim-list");
        Check("D.sourceFirstVictim", FirstVictim(d), "Source-order projection only; actual UI initial selection NOT_RUN");
        Check("D.resourceIds", Join(d.Resources.Select(r => r.SourceId)), "/deadlock/resource-list");
        Check("D.sameObjectDistinctResources", d.Resources.Where(r => r.ObjectName == "synthetic.Table").Select(r => r.Id).Distinct().Count(), "key-ac and key-cb remain separate despite equal object/index names");
        Check("D.edgeFacts", Join(d.Graph.Edges.Select(e => $"{e.FromProcessId}>{e.ToProcessId}:{e.Resource.SourceId}:{e.RequestedMode}:{e.HeldMode}").Order()), "/deadlock/resource-list/*/{owner-list,waiter-list}");
        Check("D.aSql", d.Processes.Single(p => p.Id == "a").Inputbuf.Trim(), "/deadlock/process-list/process[@id='a']/inputbuf");
        Check("D.aFrame", Join(d.Processes.Single(p => p.Id == "a").ExecutionStack.Select(f => $"{f.Procname}:{f.Line}:{f.Statement.Trim()}")), "/deadlock/process-list/process[@id='a']/executionStack/frame");
        Check("D.bFrames", d.Processes.Single(p => p.Id == "b").ExecutionStack.Count, "process b has no executionStack; inputbuf cannot replace it");
        var exchange = d.Resources.Single(r => r.SourceId == "exchange-ab");
        Check("D.exchangeNoInventedMode", exchange.Owners.All(o => o.Mode == "") && exchange.Waiters.All(w => w.Mode == ""), "exchangeEvent has activities but no mode attributes");
        Check("D.requiredDiagnostics", new[] { "RULE_DEADLOCK_PARALLEL", "RULE_DEADLOCK_RANGE", "RULE_DEADLOCK_CHAIN" }.All(id => d.Patterns.Any(p => p.RuleId == id)), "Product contracts: ECID/exchange, actual Range* modes, waiter-owner dependencies");
        Check("D.noUnfoundedLookup", d.Patterns.Any(p => p.RuleId == "RULE_DEADLOCK_LOOKUP"), "Same index/resources + SELECT synthetic do not establish lookup");
        var range = d.Patterns.Single(p => p.RuleId == "RULE_DEADLOCK_RANGE");
        Check("D.rangeConfidence", range.Confidence, "Product range-mode evidence contract"); Check("D.rangeSeverity", range.Severity, "Product diagnostic policy");
        Check("D.diagnosticLimits", d.Patterns.All(p => p.Limitations.Any(l => l.Contains("不能"))), "Snapshot cannot establish chronology or production cause");
        Write("deadlock-observed.json", new { d.Processes, d.Resources, Edges = d.Graph.Edges.Select(e => new { e.FromProcessId, e.ToProcessId, Resource = e.Resource.SourceId, e.RequestedMode, e.HeldMode }), d.Patterns });
    }
    private static void DeadlockOrder()
    {
        Layer = "FrozenCore"; var doc = Read("deadlock.xdl");
        doc.Root!.Element("victim-list")!.ReplaceNodes(new XElement("victimProcess", new XAttribute("id", "c")), new XElement("victimProcess", new XAttribute("id", "a")));
        doc.Save(Path.Combine(Output, "deadlock-victim-order-variant.xdl"));
        Check("D.reversedVictimsFirst", FirstVictim(new DeadlockAnalysisService().Analyze(doc)), "victim-list c,a; process-list a,b,c; expected first known a");
        var processes = doc.Root.Element("process-list")!; var nodes = processes.Elements().Reverse().ToArray(); processes.ReplaceNodes(nodes);
        doc.Save(Path.Combine(Output, "deadlock-process-order-variant.xdl"));
        Check("D.reorderedProcessesFirst", FirstVictim(new DeadlockAnalysisService().Analyze(doc)), "process-list deliberately reordered c,b,a; this is semantically significant for initial selection");
    }
    private static void DeadlockMissing()
    {
        Layer = "FrozenCore"; var doc = Read("deadlock.xdl");
        doc.Root!.Element("victim-list")!.ReplaceNodes(new XElement("victimProcess", new XAttribute("id", "ghost")), new XElement("victimProcess", new XAttribute("id", "a")));
        doc.Root.Element("process-list")!.Elements().Single(p => (string?)p.Attribute("id") == "b").Element("inputbuf")!.Remove();
        doc.Save(Path.Combine(Output, "deadlock-missing-variant.xdl"));
        var d = new DeadlockAnalysisService().Analyze(doc);
        Check("D.danglingVictims", Join(d.Graph.VictimProcessIds.Order()), "victim-list contains ghost not present in process-list");
        Check("D.danglingWarning", d.Warnings.Any(w => w.Contains("ghost")), "Missing victim reference must be explicit");
        Check("D.missingSqlPreserved", !d.Processes.Single(p => p.Id == "b").RawXml.Contains("inputbuf"), "Removed inputbuf must remain absent in raw process evidence");
        Check("D.missingStackPreserved", d.Processes.Single(p => p.Id == "b").ExecutionStack.Count, "Missing stack cannot be invented");
    }
    private static void DeadlockNegative()
    {
        Layer = "FrozenCore"; var doc = Read("deadlock.xdl");
        foreach (var mode in doc.Descendants().Attributes("mode").Where(a => a.Value.StartsWith("Range")).ToArray()) mode.Value = "X";
        doc.Save(Path.Combine(Output, "deadlock-no-range-variant.xdl"));
        Check("D.noRangeDiagnostic", new DeadlockAnalysisService().Analyze(doc).Patterns.Any(p => p.RuleId == "RULE_DEADLOCK_RANGE"), "No Range mode remains; serializable isolation alone is not range-lock evidence");
    }
    private static void PlanCase(string app, string variant)
    {
        var doc = Read("plan.sqlplan");
        var node = doc.Descendants(Ns + "StmtSimple").First().Descendants(Ns + "RelOp").Single(e => (string?)e.Attribute("NodeId") == "1");
        if (variant == "negative") node.Descendants(Ns + "RunTimeCountersPerThread").Single().SetAttributeValue("ActualRows", "100");
        if (variant == "missing") node.Element(Ns + "RunTimeInformation")!.Remove();
        if (variant == "executions") node.Descendants(Ns + "RunTimeCountersPerThread").Single().Attribute("ActualExecutions")!.Remove();
        doc.Save(Path.Combine(Output, "plan-" + variant + ".sqlplan"));
        Layer = "IndependentXml";
        if (variant == "positive")
        {
            Check("P.estimated", node.Attribute("EstimateRows")!.Value, "/ShowPlanXML/BatchSequence/Batch[1]/Statements/StmtSimple[1]/QueryPlan/RelOp/NestedLoops/RelOp[@NodeId='1']/@EstimateRows");
            Check("P.output", node.Descendants(Ns + "RunTimeCountersPerThread").Single().Attribute("ActualRows")!.Value, "same operator /RunTimeInformation/RunTimeCountersPerThread[@Thread='0']/@ActualRows");
            Check("P.executions", node.Descendants(Ns + "RunTimeCountersPerThread").Single().Attribute("ActualExecutions")!.Value, "same operator /RunTimeInformation/RunTimeCountersPerThread/@ActualExecutions");
        }
        var model = PlanIdentityAdapter.GetDocument(doc)!;
        var facts = PlanOperatorFactsService.Get(node, Ns);
        var engine = new RuleEngine(Path.Combine(app, "RuleConfiguration.json")); engine.RegisterRule(new RowEstimateMismatchRule());
        var report = engine.AnalyzeNodeDetailed(node, Ns); var run = report.Runs.Single(); Layer = "FrozenCore";
        Write("plan-" + variant + "-observed.json", new { Model = model, Facts = facts, Rules = report });
        if (variant == "positive")
        {
            Check("P.counts", $"{model.Batches.Count}|{model.Statements.Count}|{model.QueryPlans.Count}|{model.Operators.Count}", "Independent count: 2 batches, 4 statements including USE/cursor, 4 QueryPlans, 6 RelOps");
            Check("P.node1Scopes", Join(model.Operators.Where(o => o.Key.NodeId == "1").Select(o => $"{o.Key.QueryPlan.Statement.Batch.BatchOrdinal}:{o.Key.QueryPlan.Statement.StatementOrdinal}:{o.Objects.Single().Identity.Schema}")), "Repeated NodeId 1 must remain scoped to sales versus audit statements");
            Check("P.sql", Join(model.Statements.Select(s => s.Text)), "StatementText in source order");
            Check("P.cursorObject", model.Operators.Last().Objects.Single().Identity.Object, "Cursor operation 2 raw [T.part]]x] decodes to T.part]x");
            Check("P.estimated", facts.EstimatedRows.Value, "operator-local EstimateRows"); Check("P.output", facts.OutputRows.Value, "ActualRows, rows");
            Check("P.executions", facts.LogicalExecutions.Value, "One explicit worker execution"); Check("P.rowsPerExecution", facts.RowsPerExecution.Value, "10000 / 1, rows/execution");
            Check("P.cpuMissing", facts.CpuTime.Value == null, "ActualCPUms absent"); Check("P.elapsedMissing", facts.ElapsedTime.Value == null, "ActualElapsedms absent");
            var other = model.Operators.Single(o => o.Key.NodeId == "1" && o.Key.QueryPlan.Statement.StatementOrdinal == 2);
            Check("P.otherStatementActualMissing", other.Facts!.OutputRows.Value == null, "Other statement NodeId 1 has no runtime counters");
            Check("P.positiveStatus", run.Status, "RULE004 >=100 ratio => Critical; product policy");
            var finding = report.Diagnostics.Single();
            Check("P.positiveSeverity", finding.Severity, "10000 / max(1,min(100,10000)) = 100");
            var location = finding.Location;
            Check("P.positiveScope", $"{location.Batch!.BatchOrdinal}:{location.Statement!.StatementOrdinal}:{location.QueryPlan!.QueryPlanOrdinal}:{location.Operator!.NodeId}", "B1/S1/Q1/NodeId1");
            Check("P.positiveRatio", finding.Evidence.Single(e => e.Name == "DeviationRatio").Value, "Independent arithmetic: 100");
            Check("P.positiveLimits", finding.Limitations.Any(l => l.Contains("不能")), "No proven statistics or join-algorithm cause");
            Check("P.noInventedRootCause", finding.Hypotheses.Any(h => h.Contains("不能确定根因")), "Explicit root-cause uncertainty");
        }
        else if (variant == "negative") { Check("P.negativeStatus", run.Status, "ActualRows=EstimateRows=100, ratio1 => no hit"); Check("P.negativeCount", report.Diagnostics.Count, "No diagnostic expected"); }
        else if (variant == "missing") { Check("P.missingStatus", run.Status, "No RunTimeInformation"); Check("P.missingReason", run.ReasonCode, "Missing actual evidence must be skipped, not no-hit"); Check("P.missingCount", report.Diagnostics.Count, "No fabricated diagnostic"); Check("P.missingActual", facts.OutputRows.Value == null, "No fabricated actual rows"); }
        else Check("P.missingExecutionsStatus", run.Status, "ActualRows without logical execution count cannot be compared per execution");
    }
}
