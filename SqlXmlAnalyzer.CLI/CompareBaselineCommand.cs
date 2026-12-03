using System.Text.Json;
using System.Text.Json.Serialization;
using System.Xml.Linq;
using SqlXmlAnalyzer.Application.Services;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Comparison;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.CLI;

public static class CompareBaselineCommand
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, MaxDepth = 48 };

    public static int Run(string[] args, DocumentReadOptions readOptions, CancellationToken token = default, string? readOptionsPath = null,
        IDiagnosticDocumentReader? documentReader = null)
    {
        using var operation = LogContext.BeginOperation("CLI.CompareBaseline");
        string format = "json";
        try
        {
            token.ThrowIfCancellationRequested();
            if (args.Length < 2) throw new ArgumentException("BASELINE_ARGUMENTS_INVALID");
            string beforePath = args[0], afterPath = args[1];
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (int i = 2; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length || args[i] is not ("--config" or "--format" or "--output" or "--snapshot-output" or "--fail-on")
                    || args[i + 1].StartsWith("--", StringComparison.Ordinal) || !options.TryAdd(args[i], args[i + 1]))
                    throw new ArgumentException("BASELINE_ARGUMENTS_INVALID");
            }
            format = options.GetValueOrDefault("--format", "json");
            if (format is not ("json" or "text" or "junit")) throw new ArgumentException("BASELINE_FORMAT_INVALID");
            string gate = options.GetValueOrDefault("--fail-on", "Warning");
            IssueSeverity? failOn = gate.Equals("None", StringComparison.OrdinalIgnoreCase) ? null
                : Enum.TryParse<IssueSeverity>(gate, true, out var severity) && Enum.IsDefined(severity) && !char.IsDigit(gate[0])
                    ? severity : throw new ArgumentException("BASELINE_GATE_INVALID");
            string? configPath = options.GetValueOrDefault("--config");
            var engine = new RuleEngine(configPath);
            engine.RegisterDefaultRules();
            var configuration = engine.ConfigurationLoadResult.Document ?? RuleConfigurationDocument.Defaults;
            var versions = engine.RegisteredRules.ToDictionary(r => r.Metadata.RuleId, r => r.Metadata.Version, StringComparer.Ordinal);
            var inputs = new List<string?> { configPath, engine.ConfigurationLoadResult.ResolvedPath, readOptionsPath };
            DiagnosticBaseline ReadPlans(string path)
            {
                var files = Files(path, token);
                var captures = new List<BaselineCapture>();
                long bytes = 0;
                foreach (string file in files)
                {
                    token.ThrowIfCancellationRequested();
                    inputs.Add(file);
                    bytes = checked(bytes + new FileInfo(file).Length);
                    if (bytes > 64L * 1024 * 1024) throw new InvalidDataException("BASELINE_INPUT_BUDGET");
                    var input = (documentReader ?? new InputRecognitionService(options: readOptions))
                        .ReadFileAsync(file, readOptions, token).GetAwaiter().GetResult().ForExecutionPlan();
                    token.ThrowIfCancellationRequested();
                    if (input.Status == InputStatus.Cancelled) throw new OperationCanceledException(token);
                    if (!input.IsSuccess) throw new InvalidDataException("BASELINE_INPUT_INVALID: " + input.ErrorCode);
                    var document = input.Document!;
                    var model = PlanIdentityAdapter.GetDocument(document, token) ?? throw new InvalidDataException("BASELINE_MODEL_MISSING");
                    if (model.QueryPlans.Count == 0) throw new InvalidDataException("BASELINE_QUERY_PLAN_MISSING");
                    string source = Directory.Exists(path) ? Path.GetRelativePath(Path.GetFullPath(path), file).Replace('\\', '/') : "input";
                    captures.Add(new(source, document, model, engine.AnalyzePlanDetailed(document, document.Root!.Name.Namespace, model, input.Capabilities, token)));
                }
                return DiagnosticBaselineCapture.Create(captures, configuration.Fingerprint, versions, token);
            }
            DiagnosticBaseline baseline;
            if (Path.GetExtension(beforePath).Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                inputs.Add(beforePath);
                using var stream = new FileStream(beforePath, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (stream.Length > 16L * 1024 * 1024) throw new InvalidDataException("BASELINE_SNAPSHOT_BUDGET");
                baseline = JsonSerializer.Deserialize<DiagnosticBaseline>(stream, Json) ?? throw new InvalidDataException("BASELINE_SNAPSHOT_INVALID");
                DiagnosticBaselineComparer.Validate(baseline);
            }
            else baseline = ReadPlans(beforePath);
            var candidate = ReadPlans(afterPath);
            var result = DiagnosticBaselineComparer.Compare(baseline, candidate, failOn, token);
            string text = Render(result, format);
            string? output = options.GetValueOrDefault("--output"), snapshotOutput = options.GetValueOrDefault("--snapshot-output");
            if (output != null && snapshotOutput != null && Path.GetFullPath(output).Equals(Path.GetFullPath(snapshotOutput), StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("BASELINE_OUTPUT_COLLISION");
            string? snapshotText = snapshotOutput == null ? null : JsonSerializer.Serialize(candidate, Json);
            if (snapshotText != null && System.Text.Encoding.UTF8.GetByteCount(snapshotText) > 16L * 1024 * 1024 - 3)
                throw new InvalidDataException("BASELINE_SNAPSHOT_BUDGET");
            if (System.Text.Encoding.UTF8.GetByteCount(text) > 32L * 1024 * 1024) throw new InvalidDataException("BASELINE_REPORT_BUDGET");
            if (snapshotOutput != null) ReportFileWriter.WriteText(snapshotOutput, snapshotText!, inputs.Append(output), token);
            if (output != null) ReportFileWriter.WriteText(output, text, inputs.Append(snapshotOutput), token);
            else Console.WriteLine(text);
            Logger.Debug($"ENH-A04: 基线比较完成；差异项 {result.Changes.Count}，退出码 {result.ExitCode}。");
            return result.ExitCode;
        }
        catch (OperationCanceledException) { return Failure("BASELINE_CANCELLED", 130, format); }
        catch (InvalidDataException error) when (error.Message.StartsWith("BASELINE_SCHEMA_MISMATCH:", StringComparison.Ordinal))
        {
            if (token.IsCancellationRequested) return Failure("BASELINE_CANCELLED", 130, format);
            Logger.Event(LogLevel.Error, "BASELINE_SCHEMA_MISMATCH", "基线指纹版本不兼容；请从原始计划重新生成快照。", error);
            return Failure("BASELINE_SCHEMA_MISMATCH", 2, format);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or IOException or UnauthorizedAccessException or JsonException or OverflowException)
        {
            if (token.IsCancellationRequested) return Failure("BASELINE_CANCELLED", 130, format);
            Logger.Event(LogLevel.Error, "BASELINE_INPUT_FAILED", "基线比较输入、配置或输出无效。", error);
            return Failure("BASELINE_INPUT_FAILED", 2, format);
        }
    }

    private static string[] Files(string path, CancellationToken token)
    {
        if (File.Exists(path)) return [Path.GetFullPath(path)];
        if (!Directory.Exists(path)) throw new FileNotFoundException("BASELINE_INPUT_NOT_FOUND");
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("BASELINE_INPUT_LINK");
        var files = new List<string>();
        var pending = new Stack<string>(); pending.Push(Path.GetFullPath(path));
        int visited = 0;
        while (pending.TryPop(out string? directory))
        {
            foreach (string entry in Directory.EnumerateFileSystemEntries(directory))
            {
                token.ThrowIfCancellationRequested();
                if (++visited > 10000) throw new InvalidDataException("BASELINE_TRAVERSAL_BUDGET");
                string name = Path.GetFileName(entry);
                var attributes = File.GetAttributes(entry);
                if ((attributes & FileAttributes.Directory) != 0)
                {
                    if (name.ToLowerInvariant() is ".git" or "bin" or "obj" or ".vs" or "backups"
                        || name.StartsWith("publish-", StringComparison.OrdinalIgnoreCase) || name.StartsWith(".tmp.", StringComparison.OrdinalIgnoreCase)) continue;
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("BASELINE_INPUT_LINK");
                    pending.Push(entry);
                }
                else if (Path.GetExtension(entry).Equals(".sqlplan", StringComparison.OrdinalIgnoreCase))
                {
                    if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("BASELINE_INPUT_LINK");
                    files.Add(entry);
                    if (files.Count > 256) throw new InvalidDataException("BASELINE_FILE_BUDGET");
                }
            }
        }
        if (files.Count == 0) throw new InvalidDataException("BASELINE_NO_INPUTS");
        return files.Order(StringComparer.Ordinal).ToArray();
    }

    private static int Failure(string reason, int code, string format)
    {
        Console.Error.WriteLine(reason + ": compare-baseline <baseline.sqlplan|directory|snapshot.json> <candidate.sqlplan|directory> [--format json|text|junit] [--fail-on Info|Warning|Critical|None] [--config file] [--output file] [--snapshot-output file]");
        Console.WriteLine(Render(new(DiagnosticBaseline.CurrentVersion, false, code, [reason], []), format));
        return code;
    }

    private static string Render(BaselineComparison result, string format)
    {
        if (format == "text") return $"{result.SchemaVersion} Complete={result.Complete} ExitCode={result.ExitCode}\n"
            + string.Join("\n", result.Reasons.Concat(result.Changes.Select(c => $"{c.Kind}: {(c.After ?? c.Before)!.SemanticCode} {(c.After ?? c.Before)!.Severity} {(c.After ?? c.Before)!.Location}")));
        if (format == "junit")
        {
            var cases = result.Changes.Select(c => new XElement("testcase", new XAttribute("name", c.Kind + ":" + (c.After ?? c.Before)!.Fingerprint),
                c.Kind == "Unmatched" ? new XElement("error", "Ambiguous identity") : null,
                c.Blocks ? new XElement("failure", c.After!.SemanticCode) : null)).ToList();
            if (!result.Complete && cases.Count == 0) cases.Add(new XElement("testcase", new XAttribute("name", "comparison"), new XElement("error", string.Join(",", result.Reasons))));
            return new XElement("testsuite", new XAttribute("name", "compare-baseline"), new XAttribute("tests", cases.Count),
                new XAttribute("failures", cases.Count(c => c.Element("failure") != null)), new XAttribute("errors", cases.Count(c => c.Element("error") != null)), cases).ToString();
        }
        return JsonSerializer.Serialize(result, Json);
    }
}
