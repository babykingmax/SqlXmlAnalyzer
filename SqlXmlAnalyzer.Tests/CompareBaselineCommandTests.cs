using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using SqlXmlAnalyzer.CLI;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class CompareBaselineCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-baseline-" + Guid.NewGuid().ToString("N"));
    public CompareBaselineCommandTests() => Directory.CreateDirectory(_root);
    private string Plan(string name, string node = "0")
    {
        string path = Path.Combine(_root, name + ".sqlplan");
        File.WriteAllText(path, PlanIdentityModelTests.Wrap($"<StmtSimple StatementText='SELECT * FROM dbo.T' StatementId='1'><QueryPlan><RelOp NodeId='{node}' PhysicalOp='Table Scan' LogicalOp='Table Scan' EstimateRows='1'><RunTimeInformation><RunTimeCountersPerThread Thread='0' ActualRows='10000' ActualExecutions='1'/></RunTimeInformation><TableScan><Object Server='[s]' Database='[d]' Schema='[dbo]' Table='[T]'/></TableScan></RelOp></QueryPlan></StmtSimple>"));
        return path;
    }
    private static (int Code, string Output, string Error) Run(string[] args, CancellationToken token = default, string? readOptions = null,
        IDiagnosticDocumentReader? reader = null)
    {
        var stdout = Console.Out; var stderr = Console.Error;
        using var output = new StringWriter(); using var errors = new StringWriter();
        try
        {
            Console.SetOut(output); Console.SetError(errors);
            int code = CompareBaselineCommand.Run(args, new DocumentReadOptions(), token, readOptions, reader);
            Logger.Flush();
            return (code, output.ToString(), errors.ToString());
        }
        finally { Console.SetOut(stdout); Console.SetError(stderr); }
    }

    [Fact]
    public void Run_NodeRenumberedPlansReturnPureJsonAndZero()
    {
        var result = Run([Plan("before"), Plan("after", "99")]);
        result.Code.Should().Be(0);
        using var json = JsonDocument.Parse(result.Output);
        json.RootElement.GetProperty("Complete").GetBoolean().Should().BeTrue();
        json.RootElement.GetProperty("Changes").EnumerateArray().Should().OnlyContain(e => e.GetProperty("Kind").GetString() == "Unchanged");
    }

    [Fact]
    public void Run_SnapshotRoundtripAndVersionMismatchRemainExplicit()
    {
        string plan = Plan("input"), snapshot = Path.Combine(_root, "baseline.json");
        Run([plan, plan, "--snapshot-output", snapshot]).Code.Should().Be(0);
        Run([snapshot, plan]).Code.Should().Be(0);
        var json = JsonNode.Parse(File.ReadAllText(snapshot))!;
        json["RuleVersions"]!["RULE_004_EST_ROW_MISMATCH"] = "future";
        File.WriteAllText(snapshot, json.ToJsonString());
        var mismatch = Run([snapshot, plan]);
        mismatch.Code.Should().Be(2);
        mismatch.Output.Should().Contain("RULE_VERSION_MISMATCH");
    }

    [Fact]
    public void Run_ExplicitEmptySnapshotBlocksNewWarningsAndHonorsNoneGate()
    {
        string plan = Plan("input"), snapshot = Path.Combine(_root, "baseline.json");
        Run([plan, plan, "--snapshot-output", snapshot]).Code.Should().Be(0);
        var json = JsonNode.Parse(File.ReadAllText(snapshot))!;
        json["Entries"] = new JsonArray();
        File.WriteAllText(snapshot, json.ToJsonString());
        Run([snapshot, plan]).Code.Should().Be(1);
        Run([snapshot, plan, "--fail-on", "None"]).Code.Should().Be(0);
        var junit = Run([snapshot, plan, "--format", "junit", "--fail-on", "Critical"]);
        var xml = SafeXmlHelper.ParseSafe(junit.Output);
        xml.Root!.Name.LocalName.Should().Be("testsuite");
        int failures = xml.Descendants("failure").Count();
        failures.Should().BeGreaterThan(0);
        xml.Descendants("testcase").Where(e => e.Element("failure") != null).Should().OnlyContain(e => e.Value.Length > 0);
    }

    [Fact]
    public void Run_PreviousFingerprintVersionRequiresRecaptureWithoutPublishingOutputs()
    {
        string plan = Plan("input"), snapshot = Path.Combine(_root, "old-baseline.json");
        Run([plan, plan, "--snapshot-output", snapshot]).Code.Should().Be(0);
        var json = JsonNode.Parse(File.ReadAllText(snapshot))!;
        json["SchemaVersion"] = "ENH-A04/1.0";
        File.WriteAllText(snapshot, json.ToJsonString());
        string output = Path.Combine(_root, "comparison.json"), candidate = Path.Combine(_root, "candidate.json");
        var result = Run([snapshot, plan, "--output", output, "--snapshot-output", candidate]);
        result.Code.Should().Be(2);
        using var response = JsonDocument.Parse(result.Output);
        response.RootElement.GetProperty("Complete").GetBoolean().Should().BeFalse();
        response.RootElement.GetProperty("Reasons").EnumerateArray().Select(e => e.GetString())
            .Should().Contain("BASELINE_SCHEMA_MISMATCH");
        File.Exists(output).Should().BeFalse();
        File.Exists(candidate).Should().BeFalse();
    }

    [Fact]
    public void Run_MalformedEmptyAndCancelledInputsNeverReturnSuccess()
    {
        string invalid = Path.Combine(_root, "broken.sqlplan"); File.WriteAllText(invalid, "<broken>");
        Run([invalid, Plan("valid")]).Code.Should().Be(2);
        string empty = Path.Combine(_root, "empty"); Directory.CreateDirectory(empty);
        Run([empty, empty]).Code.Should().Be(2);
        Run(["unused", "unused"], new CancellationToken(true)).Code.Should().Be(130);
        Run([Plan("a"), Plan("b"), "--format", "csv"]).Code.Should().Be(2);
    }

    [Fact]
    public void Run_CancelledDuringActualFileReadReturns130WithoutPublishingOutputs()
    {
        string plan = Plan("cancelled"), output = Path.Combine(_root, "result.json"), snapshot = Path.Combine(_root, "snapshot.json");
        using var cancellation = new CancellationTokenSource();
        int reads = 0;
        var reader = new InputRecognitionService(openRead: path =>
        {
            reads++;
            cancellation.Cancel();
            return File.OpenRead(path);
        });
        var result = Run([plan, plan, "--output", output, "--snapshot-output", snapshot], cancellation.Token, reader: reader);
        reads.Should().Be(1);
        result.Code.Should().Be(130);
        result.Output.Should().Contain("BASELINE_CANCELLED").And.NotContain("BASELINE_INPUT_FAILED");
        File.Exists(output).Should().BeFalse();
        File.Exists(snapshot).Should().BeFalse();
    }

    [Theory]
    [InlineData("<StmtSimple><QueryPlan/></StmtSimple>")]
    [InlineData("<StmtSimple StatementText='SELECT 1'><QueryPlan/></StmtSimple>")]
    [InlineData("<StmtSimple><QueryPlan><RelOp NodeId='0' PhysicalOp='Constant Scan' LogicalOp='Constant Scan'><ConstantScan/></RelOp></QueryPlan></StmtSimple>")]
    public void Run_EmptyOrUnidentifiedQueryPlanCannotActAsAValidEmptyBaseline(string statement)
    {
        string path = Path.Combine(_root, "incomplete.sqlplan");
        File.WriteAllText(path, PlanIdentityModelTests.Wrap(statement));
        var result = Run([path, path]);
        result.Code.Should().Be(2);
        using var json = JsonDocument.Parse(result.Output);
        json.RootElement.GetProperty("Complete").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public void Run_OutputCannotReplacePlansConfigurationOrReadOptions()
    {
        string plan = Plan("input"), original = File.ReadAllText(plan);
        Run([plan, plan, "--output", plan]).Code.Should().Be(2);
        File.ReadAllText(plan).Should().Be(original);
        string options = Path.Combine(_root, "limits.json"); File.WriteAllText(options, "{}");
        Run([plan, plan, "--output", options], readOptions: options).Code.Should().Be(2);
        File.ReadAllText(options).Should().Be("{}");
        var engine = new RuleEngine(); string configuration = engine.ConfigurationLoadResult.ResolvedPath;
        if (File.Exists(configuration))
        {
            string saved = File.ReadAllText(configuration);
            Run([plan, plan, "--output", configuration]).Code.Should().Be(2);
            File.ReadAllText(configuration).Should().Be(saved);
        }
    }

    public void Dispose() { Logger.Shutdown(); Directory.Delete(_root, true); }
}
