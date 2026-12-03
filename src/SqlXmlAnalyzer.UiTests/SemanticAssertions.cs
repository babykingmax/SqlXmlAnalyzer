using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using SqlXmlAnalyzer;

namespace SqlXmlAnalyzer.UiTests;

public sealed record ProcessExpected(string Id, string Spid, string Ecid, int Ordinal, string Sql, Dictionary<string, string> Attributes, int FrameCount)
{
    public string Identity => $"SPID {Spid} · ECID {Ecid} · 进程 ID {Id}";
    public string Path => $"/deadlock[1]/process-list[1]/process[{Ordinal}]";
}
public sealed record RelationExpected(string ResourceId, string Kind, string Waiter, string Owner, string NodeId, string WaitType, string? RequestedMode, string? HeldMode, string Path);
public sealed record PlanExpected(string Namespace, int Batch, int Statement, int QueryPlan, string StatementId, string StatementLabel, string Sql, string NodeId, int OperatorOrdinal, string PhysicalOp, string LogicalOp, string EstimateRows, string ActualRows, string ActualExecutions, string Database, string Schema, string Table, string Alias, string RuleId, string Title, string Evidence, string Ratio)
{
    public string QueryPath => string.Concat(new[] { "ShowPlanXML[1]", "BatchSequence[1]", $"Batch[{Batch}]", "Statements[1]", $"StmtSimple[{Statement}]", $"QueryPlan[{QueryPlan}]" }.Select(x => "/{" + Namespace + "}" + x));
    public string NodePath(string node) => QueryPath + "/{" + Namespace + "}RelOp[1]" + (node == "0" ? "" : "/{" + Namespace + "}NestedLoops[1]/{" + Namespace + "}RelOp[1]");
}
public sealed record UiExpected(string AppBuildId, string Derivation, string SqlNormalization, Dictionary<string, string> FixtureHashes, int Event, ProcessExpected[] Processes, RelationExpected Relation, PlanExpected Plan)
{
    public static UiExpected Load(string path) => JsonSerializer.Deserialize<UiExpected>(File.ReadAllText(path)) ?? throw new InvalidDataException("UI expected missing");
    public ProcessExpected Process(string id) => Processes.Single(p => p.Id == id);
}

public static class SemanticAssertions
{
    public static string NormalizeSql(string value) => value.Replace("\r\n", "\n").Replace('\r', '\n');
    public static void Equal(object? expected, object? actual, string fact)
    {
        if (!Equals(expected, actual)) throw new ProbeIssue("FAIL", "UNCONFIRMED", $"{fact}; expected={JsonSerializer.Serialize(expected)}; actual={JsonSerializer.Serialize(actual)}");
    }
    private static XElement Xml(string text) => SafeXmlHelper.ParseSafe(text).Root ?? throw new InvalidDataException("Missing XML root");
    private static void Attribute(XElement e, string name, string? expected) => Equal(expected, (string?)e.Attribute(name), e.Name.LocalName + "/@" + name);
    public static void Sql(string actual, string expected) => Equal(NormalizeSql(expected), NormalizeSql(actual), "SQL: line-ending normalization only");
    public static void FileAndEvent(string source, string file, int eventIndex)
    {
        string first = NormalizeSql(source).Split('\n')[0]; string suffix = $" · 死锁事件 {eventIndex}";
        Equal(true, first.EndsWith(suffix, StringComparison.Ordinal), "file/event source suffix");
        Equal(true, Path.GetFullPath(file).Equals(Path.GetFullPath(first[..^suffix.Length]), StringComparison.OrdinalIgnoreCase), "canonical Windows source file");
    }
    public static void ProcessSource(string source, string file, int eventIndex, ProcessExpected process, bool xml)
    {
        FileAndEvent(source, file, eventIndex);
        string[] lines = NormalizeSql(source).Split('\n');
        Equal(process.Identity + (xml ? "" : " · inputbuf"), lines.ElementAtOrDefault(1), "raw process/SPID/ECID/source kind");
        string expectedPath = process.Path + (xml ? "" : "/inputbuf[1]");
        string pattern = xml ? @"(?:^|\n)XML 来源：XML：(?<path>[^；\r\n]+)；" : @"(?:^|\n)事件 (?<event>\d+) · (?<path>[^\r\n]+?)(?: · XML 行 | · 未采集行列位置|$)";
        var match = Regex.Match(NormalizeSql(source), pattern);
        Equal(true, match.Success, "source format"); Equal(expectedPath, match.Groups["path"].Value, "exact process XML path");
        if (!xml) Equal(eventIndex.ToString(), match.Groups["event"].Value, "source event");
        else Equal(eventIndex.ToString(), Regex.Match(source, @"；源事件：(?<event>\d+)(?:；|$)").Groups["event"].Value, "XML source event");
    }
    public static void ProcessXml(string text, ProcessExpected process)
    {
        var e = Xml(text); Equal("process", e.Name.ToString(), "XML root");
        foreach (var a in process.Attributes) Attribute(e, a.Key, a.Value);
        foreach (var optional in new[] { "hostname", "loginname", "waitresource", "waittime", "transactionname" }) Attribute(e, optional, null);
        if (!process.Attributes.ContainsKey("isolationlevel")) Attribute(e, "isolationlevel", null);
        Sql(e.Elements("inputbuf").Single().Value, process.Sql);
        var frames = e.Elements("executionStack").Elements("frame").ToArray(); Equal(process.FrameCount, frames.Length, "executionStack frame count");
        if (process.FrameCount == 1) { var frame = frames.Single(); Attribute(frame, "procname", "synthetic"); Attribute(frame, "line", "1"); Attribute(frame, "sqlhandle", "synthetic"); Sql(frame.Value, process.Sql); }
    }
    public static void RelationText(string actual, UiExpected expected)
    {
        string[] lines = NormalizeSql(actual).Split('\n');
        Equal(true, lines.Any(x => x.StartsWith("等待依赖（EdgeId） · ", StringComparison.Ordinal)), "relation kind");
        Equal(true, lines.Contains("等待：" + expected.Process(expected.Relation.Waiter).Identity), "waiter identity");
        Equal(true, lines.Contains("持有：" + expected.Process(expected.Relation.Owner).Identity), "owner identity");
        Equal(true, lines.Contains("请求 未采集 / 持有 未采集"), "exchange missing modes");
        // DeadlockXmlParser preserves absent objectname as the existing UI marker '(未知)'.
        Equal(true, lines.Any(x => x.StartsWith("(未知) · 原始 ID " + expected.Relation.ResourceId + " · 资源 ID ", StringComparison.Ordinal)), "resource original ID; missing object name");
    }
    public static void RelationXml(string text, RelationExpected expected)
    {
        var e = Xml(text); Equal(expected.Kind, e.Name.ToString(), "resource XML kind");
        Attribute(e, "id", expected.ResourceId); Attribute(e, "nodeId", expected.NodeId); Attribute(e, "WaitType", expected.WaitType);
        var owner = e.Element("owner-list")!.Elements("owner").Single(); var waiter = e.Element("waiter-list")!.Elements("waiter").Single();
        Attribute(owner, "id", expected.Owner); Attribute(waiter, "id", expected.Waiter);
        Attribute(owner, "mode", expected.HeldMode); Attribute(waiter, "mode", expected.RequestedMode);
        Attribute(waiter, "requestType", null); Attribute(e, "objectname", null); Attribute(e, "indexname", null);
    }
    public static string PlanSource(string actual, string file, PlanExpected expected, string node, string? documentId = null)
    {
        string source = NormalizeSql(actual);
        var fileMatch = Regex.Match(source, @"^来源：(?<file>[^；\r\n]+)；");
        Equal(true, fileMatch.Success, "plan source file label");
        Equal(true, Path.GetFullPath(file).Equals(Path.GetFullPath(fileMatch.Groups["file"].Value), StringComparison.OrdinalIgnoreCase), "canonical Windows plan source file");
        var match = Regex.Match(source, @"(?:^|\n)XML：(?<path>[^；\r\n]+)；[^\r\n]*\n(?<scope>[^\r\n]+)(?:\n|$)");
        Equal(true, match.Success, "plan source target/path+scope pair");
        Equal(expected.NodePath(node), match.Groups["path"].Value, "plan operator full XML path");
        string suffix = $"/B{expected.Batch}/S{expected.Statement}/Q{expected.QueryPlan}/N{node}/O{(node == "0" ? 1 : expected.OperatorOrdinal)}";
        string scope = match.Groups["scope"].Value;
        Equal(true, scope.EndsWith(suffix, StringComparison.Ordinal), "full plan scope");
        string id = scope[..^suffix.Length]; Equal(true, id.Length > 0 && !id.Contains('/'), "document identity present");
        if (documentId != null) Equal(documentId, id, "same runtime document identity");
        return id;
    }
    public static void PlanXml(string text, PlanExpected expected, string node)
    {
        var e = Xml(text); XNamespace ns = expected.Namespace;
        Equal(ns + "RelOp", e.Name, "plan XML namespace/root"); Attribute(e, "NodeId", node);
        Attribute(e, "PhysicalOp", node == "0" ? "Nested Loops" : expected.PhysicalOp);
        Attribute(e, "LogicalOp", node == "0" ? "Inner Join" : expected.LogicalOp);
        Attribute(e, "EstimateRows", node == "0" ? "1" : expected.EstimateRows);
        if (node == "0") return;
        var counters = e.Element(ns + "RunTimeInformation")!.Elements(ns + "RunTimeCountersPerThread").Single();
        Attribute(counters, "Thread", "0"); Attribute(counters, "ActualRows", expected.ActualRows); Attribute(counters, "ActualExecutions", expected.ActualExecutions);
        Attribute(counters, "ActualCPUms", null); Attribute(counters, "ActualElapsedms", null);
        var obj = e.Element(ns + "TableScan")!.Elements(ns + "Object").Single();
        Attribute(obj, "Database", expected.Database); Attribute(obj, "Schema", expected.Schema); Attribute(obj, "Table", expected.Table); Attribute(obj, "Alias", expected.Alias); Attribute(obj, "FutureField", "retained");
    }
}
