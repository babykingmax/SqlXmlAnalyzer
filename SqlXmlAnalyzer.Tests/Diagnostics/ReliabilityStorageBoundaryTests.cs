using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Security.AccessControl;
using System.Security.Principal;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Tests.Diagnostics;

public sealed class ReliabilityStorageBoundaryTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-boundaries-" + Guid.NewGuid().ToString("N"));
    public ReliabilityStorageBoundaryTests() => Directory.CreateDirectory(_root);

    [Fact]
    public void ManagedLogs_DefaultCapacityReservesActiveFileAndPreservesForeignFiles()
    {
        var paths = Enumerable.Range(0, 10).Select(i => LogFile(10L * 1024 * 1024, DateTime.UtcNow.AddHours(i - 20))).ToArray();
        string foreign = Path.Combine(_root, "SqlXmlAnalyzer_user.log");
        File.WriteAllText(foreign, "keep");
        using var storage = new LogStorage(null, new(), _root);
        storage.Write("boundary");
        File.Exists(paths[0]).Should().BeFalse();
        paths.Skip(1).Should().OnlyContain(p => File.Exists(p));
        Directory.GetFiles(_root).Sum(p => new FileInfo(p).Length).Should().BeLessThan(100L * 1024 * 1024);
        File.ReadAllText(foreign).Should().Be("keep");
    }

    [Fact]
    public void ManagedLogs_SevenDayRetentionDoesNotDeleteActiveOrRecentFiles()
    {
        string expired = LogFile(10, DateTime.UtcNow.AddDays(-8));
        string recent = LogFile(10, DateTime.UtcNow.AddDays(-6));
        string active = LogFile(10, DateTime.UtcNow.AddDays(-8));
        using var lease = new FileStream(active, FileMode.Open, FileAccess.Write, FileShare.Read);
        using var storage = new LogStorage(null, new(), _root);
        File.Exists(expired).Should().BeFalse();
        File.Exists(recent).Should().BeTrue();
        File.Exists(active).Should().BeTrue();
    }

    [Fact]
    public void ManagedLogs_RotateAtUtf8ByteBoundaryWithoutSplittingRecords()
    {
        using var storage = new LogStorage(null, new(256, 1024, 7), _root);
        string first = storage.Path;
        string record = new('字', 84); // 252 UTF-8 bytes + Windows newline = 254.
        storage.Write(record);
        storage.Path.Should().Be(first);
        storage.Write("next");
        storage.Path.Should().NotBe(first);
        File.ReadAllText(first).Should().Be(record + Environment.NewLine);
        using var reader = new StreamReader(new FileStream(storage.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        reader.ReadToEnd().Should().Be("next" + Environment.NewLine);
    }

    [Fact]
    public void Reporter_WhenBothDestinationsFail_PreservesOriginalAndReportsFailed()
    {
        string primary = Path.Combine(_root, "primary");
        string fallback = Path.Combine(_root, "fallback");
        File.WriteAllText(primary, "keep"); File.WriteAllText(fallback, "keep");
        var reporter = new UnexpectedErrorReporter(new Writer(_ => throw new Exception("must not be called")), new[] { primary, fallback });
        var result = ExceptionPolicy.Fatal(new InvalidOperationException("original fatal"), "Storage.BothFailed", reporter);
        result.DumpStatus.Should().Be("Failed");
        result.DumpCreated.Should().BeFalse();
        result.MetadataPath.Should().BeNull();
        result.Failure.Should().NotBeNullOrEmpty();
        File.ReadAllText(primary).Should().Be("keep"); File.ReadAllText(fallback).Should().Be("keep");
    }

    [Fact]
    public void Reporter_MetadataUpdateFailsAfterValidDump_PreservesDumpAndOriginalMetadata()
    {
        var reporter = new UnexpectedErrorReporter(new Writer(path =>
        {
            WriteMinimalDump(path);
            Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(path)!, "exception.json.partial"));
        }), _root);
        var result = reporter.Report(new InvalidOperationException("original metadata evidence"), "Metadata.Failure");
        result.DumpStatus.Should().Be("Captured");
        MinidumpValidator.Validate(result.DumpPath!);
        result.Failure.Should().NotBeNullOrEmpty();
        File.ReadAllText(result.MetadataPath!).Should().Contain("original metadata evidence");
        using var metadata = JsonDocument.Parse(File.ReadAllText(result.MetadataPath!));
        metadata.RootElement.GetProperty("DumpStatus").GetString().Should().Be("Pending");
        IncidentRetention.FindInterrupted(_root).Should().ContainSingle(i => i.DumpPresent);
    }

    [Fact]
    public void Reporter_DiskFullDuringCapture_RecordsFailureAndNeverPublishesPartial()
    {
        var reporter = new UnexpectedErrorReporter(new Writer(path =>
        {
            File.WriteAllText(path + ".partial", "incomplete");
            throw new IOException("disk full", unchecked((int)0x80070070));
        }), _root);
        var result = reporter.Report(new InvalidOperationException("original fault"), "Disk.Full");
        result.DumpCreated.Should().BeFalse();
        result.DumpStatus.Should().Be("Failed");
        File.ReadAllText(result.MetadataPath!).Should().Contain("original fault").And.Contain("disk full");
        IncidentRetention.FindInterrupted(_root).Should().ContainSingle(i => i.PartialPresent && !i.DumpPresent);
    }

    [Fact]
    public void Retention_500MiBBudgetEvictsOldestInactiveAndProtectsActive()
    {
        string oldest = Incident(260L * 1024 * 1024, -3);
        string newest = Incident(250L * 1024 * 1024, -2);
        string active = Incident(260L * 1024 * 1024, -4);
        using var lease = new FileStream(Path.Combine(active, "active.lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        IncidentRetention.Prune(_root);
        Directory.Exists(oldest).Should().BeFalse();
        Directory.Exists(newest).Should().BeTrue();
        Directory.Exists(active).Should().BeTrue();
    }

    [Fact]
    public void Emergency_WhenFileAndStderrFail_ReturnsFalseWithinBoundAndCanRecover()
    {
        string blocked = Path.Combine(_root, "blocked");
        File.WriteAllText(blocked, "keep");
        var original = Console.Error;
        try
        {
            Console.SetError(new BrokenWriter());
            var timer = Stopwatch.StartNew();
            EmergencyLog.WriteTo("BOTH_SINKS_FAILED", null, blocked).Should().BeFalse();
            timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
            EmergencyLog.WriteTo("RECOVERED", null, Path.Combine(_root, "emergency")).Should().BeTrue();
        }
        finally { Console.SetError(original); }
    }

    [Fact]
    public void Logger_RotationAndEmergencyDirectoriesDenyWrites_ReportsOnceAndDoesNotHang()
    {
        string main = Path.Combine(_root, "logs");
        string temporary = Path.Combine(_root, "temp");
        string emergency = Path.Combine(temporary, "SqlXmlAnalyzer", "emergency");
        Directory.CreateDirectory(main); Directory.CreateDirectory(emergency);
        var mainDirectory = new DirectoryInfo(main);
        var emergencyDirectory = new DirectoryInfo(emergency);
        var mainAcl = mainDirectory.GetAccessControl();
        var emergencyAcl = emergencyDirectory.GetAccessControl();
        var deny = new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!, FileSystemRights.CreateFiles, AccessControlType.Deny);
        var originalError = Console.Error;
        string? originalTemp = Environment.GetEnvironmentVariable("TMP");
        using var stderr = new StringWriter();
        Logger.Shutdown();
        try
        {
            Console.SetError(stderr);
            Environment.SetEnvironmentVariable("TMP", temporary);
            Logger.Initialize(customLogFilePath: Path.Combine(main, "active.log"), storageOptions: new(256, 1024, 7));
            Logger.Error("before rotation");
            var deniedMain = mainDirectory.GetAccessControl(); deniedMain.AddAccessRule(deny); mainDirectory.SetAccessControl(deniedMain);
            var deniedEmergency = emergencyDirectory.GetAccessControl(); deniedEmergency.AddAccessRule(deny); emergencyDirectory.SetAccessControl(deniedEmergency);
            var timer = Stopwatch.StartNew();
            Logger.Error("rotation fails"); Logger.Critical("fatal after storage failure");
            Logger.FileLoggingEnabled.Should().BeFalse();
            timer.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));
            stderr.ToString().Split("EventId=LOG_SINK_FAILED").Should().HaveCount(2);
            Directory.GetFiles(emergency).Should().BeEmpty();
            stderr.ToString().Should().Contain("fatal after storage failure");
        }
        finally
        {
            mainDirectory.SetAccessControl(mainAcl); emergencyDirectory.SetAccessControl(emergencyAcl);
            Environment.SetEnvironmentVariable("TMP", originalTemp);
            Console.SetError(originalError); Logger.Shutdown();
        }
    }

    [Fact]
    public void Reporter_ConcurrentDistinctExceptionsRemainSeparateIncidents()
    {
        var reporter = new UnexpectedErrorReporter(new Writer(WriteMinimalDump), _root);
        var reports = new UnexpectedErrorReport[2];
        Parallel.For(0, 2, i => reports[i] = reporter.Report(new InvalidOperationException("fault " + i), "Concurrent"));
        reports.Should().OnlyContain(r => r.DumpCreated);
        reports.Select(r => r.IncidentId).Distinct().Should().HaveCount(2);
    }

    private string LogFile(long bytes, DateTime modified)
    {
        string path = Path.Combine(_root, $"SqlXmlAnalyzer_{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}_123_{Guid.NewGuid():N}.log");
        using (var stream = File.Create(path)) stream.SetLength(bytes);
        File.SetLastWriteTimeUtc(path, modified);
        return path;
    }
    private string Incident(long bytes, int hours)
    {
        string directory = Path.Combine(_root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "run.json"), "{\"Owner\":\"SqlXmlAnalyzer\",\"Protocol\":1}");
        using (var stream = File.Create(Path.Combine(directory, "process.dmp"))) stream.SetLength(bytes);
        File.SetLastWriteTimeUtc(Path.Combine(directory, "run.json"), DateTime.UtcNow.AddHours(hours));
        return directory;
    }
    private static void WriteMinimalDump(string path)
    {
        using var writer = new BinaryWriter(File.Create(path));
        writer.Write(0x504d444dU); writer.Write(0x0000a793U); writer.Write(1U); writer.Write(32U);
        writer.Write(new byte[16]); writer.Write(0U); writer.Write(0U); writer.Write(44U);
    }
    private sealed class Writer(Action<string> write) : ICrashDumpWriter { public void Write(string path) => write(path); }
    private sealed class BrokenWriter : StringWriter { public override void WriteLine(string? value) => throw new IOException("stderr unavailable"); }
    public void Dispose() => Directory.Delete(_root, true);
}
