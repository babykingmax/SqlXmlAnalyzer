using System.IO;
using System.Text.Json;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Tests.Diagnostics;

public sealed class ReliabilityIncidentHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-incident-hardening-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Fatal_AfterRecoverableReport_PreservesIncidentAndUpdatesRecoveryState()
    {
        var writer = new MinimalWriter();
        var reporter = new UnexpectedErrorReporter(writer, _root);
        var failure = new InvalidOperationException("original failure before propagation");
        using var operation = LogContext.BeginOperation("Original.Operation");
        var first = reporter.Report(failure, "Original.Operation");

        var fatal = ExceptionPolicy.Fatal(new AggregateException(failure), "Global.Fatal", reporter);

        fatal.IncidentId.Should().Be(first.IncidentId);
        fatal.DumpPath.Should().Be(first.DumpPath);
        writer.Calls.Should().Be(1);
        using var metadata = JsonDocument.Parse(File.ReadAllText(fatal.MetadataPath!));
        metadata.RootElement.GetProperty("Terminating").GetBoolean().Should().BeTrue();
        metadata.RootElement.GetProperty("Exception").GetString().Should().Contain("original failure before propagation");
        metadata.RootElement.GetProperty("Operation").GetString().Should().Be("Original.Operation");
        IncidentRetention.FindInterrupted(_root).Should().ContainSingle(i => i.IncidentId == first.IncidentId && i.DumpPresent);
    }

    private sealed class MinimalWriter(long bytes = 44) : ICrashDumpWriter
    {
        public int Calls;
        public void Write(string path)
        {
            Calls++;
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write(0x504d444dU); writer.Write(0x0000a793U); writer.Write(1U); writer.Write(32U);
            writer.Write(new byte[16]); writer.Write(0U); writer.Write(0U); writer.Write(44U);
            writer.BaseStream.SetLength(bytes);
        }
    }

    [Fact]
    public void Report_WhenSixIncidentsComplete_KeepsFiveWithoutAnotherStartup()
    {
        var reporter = new UnexpectedErrorReporter(new MinimalWriter(), _root);
        var reports = Enumerable.Range(0, 6).Select(i => reporter.Report(new InvalidOperationException("fault " + i), "Retention.Completed")).ToArray();
        Directory.GetDirectories(_root).Should().HaveCount(5);
        File.Exists(reports[0].DumpPath).Should().BeFalse();
        reports.Skip(1).Should().OnlyContain(r => File.Exists(r.DumpPath));
    }

    [Fact]
    public void Report_WhenCompletionCrossesSizeBudget_RemovesOlderIncidentAndKeepsNewDump()
    {
        var reporter = new UnexpectedErrorReporter(new MinimalWriter(260L * 1024 * 1024), _root);
        var first = reporter.Report(new InvalidOperationException("older incident"), "Retention.Size");
        var last = reporter.Report(new InvalidOperationException("new incident"), "Retention.Size");
        last.DumpCreated.Should().BeTrue();
        File.Exists(first.DumpPath).Should().BeFalse();
        MinidumpValidator.Validate(last.DumpPath!);
        Directory.GetDirectories(_root).Should().ContainSingle();
    }

    [Fact]
    public void Fatal_WhenCachedSnapshotWasPruned_CapturesAgainWithPreviousIncidentLink()
    {
        var reporter = new UnexpectedErrorReporter(new MinimalWriter(), _root);
        var original = new InvalidOperationException("propagated after retention");
        var first = reporter.Report(original, "Original");
        for (int i = 0; i < 5; i++) reporter.Report(new InvalidOperationException("other " + i), "Other");
        File.Exists(first.DumpPath).Should().BeFalse();

        var fatal = ExceptionPolicy.Fatal(original, "Fatal", reporter);

        fatal.DumpCreated.Should().BeTrue();
        File.Exists(fatal.DumpPath).Should().BeTrue();
        using var metadata = JsonDocument.Parse(File.ReadAllText(fatal.MetadataPath!));
        metadata.RootElement.GetProperty("PreviousIncidentId").GetGuid().Should().Be(first.IncidentId!.Value);
        metadata.RootElement.GetProperty("Terminating").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public void Recovery_WhenSessionLinksToEscalatedIncident_ReturnsOneIncidentWithOriginalDump()
    {
        Guid originalId = Guid.NewGuid();
        string original = Path.Combine(_root, originalId.ToString("N"));
        string session = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        foreach (string directory in new[] { original, session })
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "run.json"), "{\"Owner\":\"SqlXmlAnalyzer\",\"Protocol\":1}");
        }
        new MinimalWriter().Write(Path.Combine(original, "process.dmp"));
        File.WriteAllText(Path.Combine(session, "linked-incident.json"), JsonSerializer.Serialize(new { IncidentId = originalId }));

        IncidentRetention.FindInterrupted(_root).Should().ContainSingle(i => i.IncidentId == originalId && i.DumpPresent);
    }

    [Fact]
    public void Completion_WhenLinkedSessionClosesWithFiveIncidents_KeepsAllFiveDumpsAndOneFatalRecovery()
    {
        var reporter = new UnexpectedErrorReporter(new MinimalWriter(), _root);
        var original = new InvalidOperationException("original escalated incident");
        var reports = new List<UnexpectedErrorReport> { reporter.Report(original, "Original") };
        for (int i = 0; i < 4; i++) reports.Add(reporter.Report(new InvalidOperationException("other " + i), "Other"));
        var fatal = ExceptionPolicy.Fatal(original, "Fatal", reporter);
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(fatal.DumpPath!)!, "run.json"), DateTime.UtcNow.AddHours(-1));
        string session = CreateLinkedSession(fatal.IncidentId!.Value);

        IncidentRetention.PruneAfterCompletion(session);

        reports.Should().OnlyContain(report => File.Exists(report.DumpPath));
        Directory.GetFiles(_root, "process.dmp", SearchOption.AllDirectories).Should().HaveCount(5);
        IncidentRetention.FindInterrupted(_root).Should().ContainSingle(i => i.IncidentId == fatal.IncidentId && i.DumpPresent);
    }

    [Fact]
    public void Completion_WhenLinkedSessionCrossesByteBudget_ProtectsLinkedDumpAndPrunesOtherIncident()
    {
        var reporter = new UnexpectedErrorReporter(new MinimalWriter(), _root);
        var first = reporter.Report(new InvalidOperationException("linked original"), "Original");
        var other = reporter.Report(new InvalidOperationException("other incident"), "Other");
        foreach (var report in new[] { first, other })
        {
            using var dump = new FileStream(report.DumpPath!, FileMode.Open, FileAccess.Write, FileShare.None);
            dump.SetLength(260L * 1024 * 1024);
        }
        File.SetLastWriteTimeUtc(Path.Combine(Path.GetDirectoryName(first.DumpPath!)!, "run.json"), DateTime.UtcNow.AddHours(-1));
        string session = CreateLinkedSession(first.IncidentId!.Value);

        IncidentRetention.PruneAfterCompletion(session);

        File.Exists(first.DumpPath).Should().BeTrue();
        MinidumpValidator.Validate(first.DumpPath!);
        File.Exists(other.DumpPath).Should().BeFalse();
    }

    private string CreateLinkedSession(Guid originalId)
    {
        string session = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(session);
        File.WriteAllText(Path.Combine(session, "run.json"), "{\"Owner\":\"SqlXmlAnalyzer\",\"Protocol\":1}");
        File.WriteAllText(Path.Combine(session, "linked-incident.json"), JsonSerializer.Serialize(new { IncidentId = originalId }));
        return session;
    }

    public void Dispose()
    {
        Logger.Shutdown();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
