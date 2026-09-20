using System.IO;
using System.Text;
using System.Xml.Linq;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using SqlXmlAnalyzer.Application.Services;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Tests.Diagnostics;

public sealed class ReliabilityFoundationTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-reliability-" + Guid.NewGuid().ToString("N"));
    public ReliabilityFoundationTests() { Directory.CreateDirectory(_directory); Logger.Shutdown(); }

    [Fact]
    public async Task Context_ConcurrentOperationsAcrossAwaitKeepDistinctIdsAndRestoreParent()
    {
        using var parent = LogContext.BeginOperation("Parent");
        Guid? parentId = LogContext.Current.OperationId;
        var identities = await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            using var child = LogContext.BeginOperation("Child");
            var before = LogContext.Current;
            await Task.Yield();
            LogContext.Current.Should().Be(before);
            return before.OperationId;
        }));
        identities.Distinct().Should().HaveCount(10);
        LogContext.Current.OperationId.Should().Be(parentId);
    }

    [Fact]
    public async Task Provider_PersistsOnlyWhitelistedScopeIdentityAndEventAcrossAwait()
    {
        string path = Path.Combine(_directory, "scope.log");
        Logger.Initialize(customLogFilePath: path);
        using var provider = new ApplicationLoggerProvider();
        var logger = provider.CreateLogger("ReliabilityTests");
        var id = Guid.NewGuid();
        using (logger.BeginScope(new Dictionary<string, object?> { ["OperationId"] = id, ["Password"] = "private-scope-secret" }))
        {
            await Task.Yield();
            logger.LogError(new EventId(2201), "safe-marker");
        }
        Logger.Shutdown();
        var text = File.ReadAllText(path);
        text.Should().Contain(id.ToString()).And.Contain("PROVIDER_2201").And.Contain("Module=ReliabilityTests").And.NotContain("private-scope-secret");
    }

    [Theory]
    [InlineData("password=super-secret", "super-secret")]
    [InlineData("token:secret-token", "secret-token")]
    [InlineData("SELECT account FROM secret_table", "secret_table")]
    [InlineData("failed C:\\Users\\private-user\\input.sqlplan", "private-user")]
    [InlineData("parameter=private-value", "private-value")]
    public void OrdinaryLog_RedactsUntrustedPayloadInMessagesAndExceptions(string payload, string secret)
    {
        string path = Path.Combine(_directory, "privacy.log");
        Logger.Initialize(customLogFilePath: path);
        Logger.Error(payload, new IOException(payload));
        Logger.Shutdown();
        File.ReadAllText(path).Should().NotContain(secret);
    }

    [Fact]
    public void XmlHelper_EmitsStructureWithoutAttributeOrElementValues()
    {
        string path = Path.Combine(_directory, "xml.log");
        Logger.Initialize(customLogFilePath: path);
        Logger.LogXmlElement(new XElement("RelOp", new XAttribute("StatementText", "private-sql"), "private-value"));
        Logger.Shutdown();
        File.ReadAllText(path).Should().NotContain("private-sql").And.NotContain("private-value");
    }

    [Fact]
    public void OversizedUnicodeMessage_IsBoundedInUtf8AndHasTruncationMarker()
    {
        string path = Path.Combine(_directory, "bounded.log");
        Logger.Initialize(customLogFilePath: path);
        Logger.Error(new string('测', 20000));
        Logger.Shutdown();
        var bytes = File.ReadAllBytes(path);
        bytes.Length.Should().BeLessThanOrEqualTo(SafeLogText.MaximumBytes);
        Encoding.UTF8.GetString(bytes).Should().Contain("[truncated]");
    }

    [Fact]
    public void Rotation_PreservesAllRecordsAndDoesNotPruneCustomDirectoryFiles()
    {
        string original = Path.Combine(_directory, "custom.log");
        string unrelated = Path.Combine(_directory, "unrelated.txt");
        File.WriteAllText(unrelated, "keep");
        Logger.Initialize(customLogFilePath: original, storageOptions: new(1024, 2048, 1));
        for (int i = 0; i < 20; i++) Logger.Error($"record-{i:D3}-end");
        Logger.Shutdown();
        var logs = Directory.GetFiles(_directory, "*.log");
        logs.Length.Should().BeGreaterThan(1);
        string text = string.Join("\n", logs.Select(File.ReadAllText));
        for (int i = 0; i < 20; i++) text.Should().Contain($"record-{i:D3}-end");
        File.ReadAllText(unrelated).Should().Be("keep");
    }

    [Fact]
    public void ReleaseFiltering_DoesNotInvokeFormatterForDisabledLevels()
    {
        using var provider = new ApplicationLoggerProvider();
        var logger = provider.CreateLogger("Filter");
        int calls = 0;
        logger.Log(Microsoft.Extensions.Logging.LogLevel.Warning, new EventId(1), "unused", null,
            (state, exception) => { calls++; return "warning"; });
        calls.Should().Be(Logger.IsDebugMode ? 1 : 0);
    }

    [Theory]
    [InlineData("io")]
    [InlineData("cancel")]
    public void TerminatingBoundary_NeverExemptsExpectedExceptionTypes(string kind)
    {
        Exception exception = kind == "io" ? new IOException("synthetic") : new OperationCanceledException();
        var classification = OperationFailureClassifier.Classify(exception, FailureBoundary.ProcessTerminating);
        classification.RequiresDump.Should().BeTrue();
        classification.CanContinue.Should().BeFalse();
        var reporter = new CountingReporter();
        ExceptionPolicy.Fatal(exception, "Test.Fatal", reporter);
        reporter.Calls.Should().Be(1);
    }

    [Fact]
    public void CancellationTimeoutAndBudgetHaveDifferentCodes()
    {
        OperationFailureClassifier.Classify(new OperationCanceledException()).Code.Should().Be("OPERATION_CANCELED");
        OperationFailureClassifier.Classify(new TimeoutException()).Kind.Should().Be(FailureKind.Timeout);
        OperationFailureClassifier.Classify(new OperationBudgetExceededException()).Code.Should().Be("BUDGET_EXCEEDED");
        OperationFailureClassifier.Classify(new IOException(), writingOutput: true).Code.Should().Be("OUTPUT_WRITE_FAILED");
    }

    private sealed class CountingReporter : IUnexpectedErrorReporter
    {
        public int Calls;
        public UnexpectedErrorReport Report(Exception exception, string operation) { Calls++; return new(null, null, "synthetic"); }
    }

    [Fact]
    public void WrappedException_UsesOneIncidentAndRetainsOriginalMetadata()
    {
        var writer = new MinimalWriter();
        var reporter = new UnexpectedErrorReporter(writer, _directory);
        var root = new InvalidOperationException("original-root");
        var first = reporter.Report(root, "First");
        var second = reporter.Report(new AggregateException(root), "Second");
        second.Should().BeSameAs(first);
        writer.Calls.Should().Be(1);
        first.IncidentId.Should().NotBeNull();
        first.DumpStatus.Should().Be("Captured");
        File.ReadAllText(first.MetadataPath!).Should().Contain("original-root").And.Contain("Captured");
    }

    [Fact]
    public void FatalReport_UsesCriticalAndPreservesTerminatingFlagForExpectedIoType()
    {
        string path = Path.Combine(_directory, "fatal.log");
        Logger.Initialize(customLogFilePath: path);
        var reporter = new UnexpectedErrorReporter(new MinimalWriter(), _directory);
        var result = ExceptionPolicy.Fatal(new IOException("synthetic terminal failure"), "FatalTest", reporter);
        Logger.Shutdown();
        File.ReadAllText(path).Should().Contain("[CRITICAL]").And.Contain(result.IncidentId!.Value.ToString());
        File.ReadAllText(result.MetadataPath!).Should().Contain("\"Terminating\": true");
    }

    [Fact]
    public void DifferentExceptionsWithSameText_HaveDifferentIncidentIds()
    {
        var reporter = new UnexpectedErrorReporter(new MinimalWriter(), _directory);
        var first = reporter.Report(new InvalidOperationException("same"), "Test");
        var second = reporter.Report(new InvalidOperationException("same"), "Test");
        (second.IncidentId == first.IncidentId).Should().BeFalse();
    }

    [Fact]
    public void Recovery_ReportsOnlyOwnedInactiveIncompleteRunsWithoutInventingDumps()
    {
        string closed = OwnedIncident(Guid.NewGuid());
        string active = OwnedIncident(Guid.NewGuid());
        using var lease = new FileStream(Path.Combine(active, "active.lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        File.WriteAllText(Path.Combine(closed, "process.dmp.partial"), "incomplete");
        var runs = IncidentRetention.FindInterrupted(_directory);
        runs.Should().ContainSingle();
        runs[0].PartialPresent.Should().BeTrue();
        runs[0].DumpPresent.Should().BeFalse();
    }

    [Fact]
    public void Retention_PreservesActiveAndUnownedFilesAndRemovesExpiredOwnedHistory()
    {
        string expired = OwnedIncident(Guid.NewGuid());
        string active = OwnedIncident(Guid.NewGuid());
        string withForeignFile = OwnedIncident(Guid.NewGuid());
        File.WriteAllText(Path.Combine(withForeignFile, "user-file.txt"), "keep");
        foreach (string directory in new[] { expired, active, withForeignFile }) File.SetLastWriteTimeUtc(Path.Combine(directory, "run.json"), DateTime.UtcNow.AddDays(-20));
        using var lease = new FileStream(Path.Combine(active, "active.lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        IncidentRetention.Prune(_directory);
        Directory.Exists(expired).Should().BeFalse();
        Directory.Exists(active).Should().BeTrue();
        File.ReadAllText(Path.Combine(withForeignFile, "user-file.txt")).Should().Be("keep");
    }

    [Fact]
    public void TerminalAnalysisState_CannotBeChangedByLateCancellationOrFailure()
    {
        using var coordinator = new SqlXmlAnalyzer.Core.Services.AnalysisSessionCoordinator();
        var session = coordinator.Begin();
        coordinator.Report(session.RequestId, SqlXmlAnalyzer.Core.Services.AnalysisOperationState.Ready).Should().BeTrue();
        coordinator.Cancel(session.RequestId).Should().BeFalse();
        coordinator.Report(session.RequestId, SqlXmlAnalyzer.Core.Services.AnalysisOperationState.Failed).Should().BeFalse();
        coordinator.Progress.State.Should().Be(SqlXmlAnalyzer.Core.Services.AnalysisOperationState.Ready);
    }

    [Theory]
    [InlineData(-2, "DB_TIMEOUT")]
    [InlineData(229, "DB_PERMISSION_DENIED")]
    [InlineData(18456, "DB_AUTHENTICATION_FAILED")]
    [InlineData(10054, "DB_CONNECTION_FAILED")]
    [InlineData(99999, "DB_ERROR_UNKNOWN")]
    public void SqlFailures_KeepKnownCodesDistinctFromUnknown(int number, string code) => SqlFailurePolicy.Classify(number).Code.Should().Be(code);

    [Fact]
    public void Logger_WhenMainLockIsHeld_UsesIndependentEmergencyOutputWithinBound()
    {
        object gate = typeof(Logger).GetField("_lock", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!.GetValue(null)!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var thread = new Thread(() => { lock (gate) { entered.Set(); release.Wait(TimeSpan.FromSeconds(10)); } });
        var old = Console.Error;
        var output = new StringWriter();
        thread.Start();
        try
        {
            entered.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
            Console.SetError(output);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Logger.Error("blocked error");
            watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
            output.ToString().Should().Contain("LOG_LOCK_UNAVAILABLE");
        }
        finally { Console.SetError(old); release.Set(); thread.Join(); }
    }

    [Fact]
    public void Logger_WhenStderrThrows_StillWritesFileWithoutRecursiveFailure()
    {
        string path = Path.Combine(_directory, "stderr-failure.log");
        Logger.Initialize(customLogFilePath: path);
        var old = Console.Error;
        try { Console.SetError(new BrokenTextWriter()); Logger.Error("primary-failure"); }
        finally { Console.SetError(old); Logger.Shutdown(); }
        File.ReadAllText(path).Should().Contain("primary-failure");
    }

    [Fact]
    public void Reporter_ReentrantWriter_DoesNotStartAnotherCapture()
    {
        UnexpectedErrorReporter? reporter = null;
        UnexpectedErrorReport? nested = null;
        var writer = new CallbackWriter(path =>
        {
            nested = reporter!.Report(new OutOfMemoryException("synthetic low memory"), "Nested");
            new MinimalWriter().Write(path);
        });
        reporter = new UnexpectedErrorReporter(writer, _directory);
        var result = reporter.Report(new InvalidOperationException("primary"), "Root");
        result.DumpCreated.Should().BeTrue();
        nested!.DumpStatus.Should().Be("Suppressed");
        Directory.GetDirectories(_directory).Should().ContainSingle();
    }

    [Fact]
    public void Reporter_ConcurrentSameException_WritesOnlyOneIncident()
    {
        var writer = new MinimalWriter();
        var reporter = new UnexpectedErrorReporter(writer, _directory);
        var failure = new InvalidOperationException("shared");
        var reports = new UnexpectedErrorReport[8];
        Parallel.For(0, reports.Length, i => reports[i] = reporter.Report(failure, "Concurrent"));
        reports.Select(r => r.IncidentId).Distinct().Should().ContainSingle();
        writer.Calls.Should().Be(1);
    }

    [Fact]
    public void Reporter_WhenDirectoryIsUnwritable_DoesNotClaimPersistence()
    {
        string blocker = Path.Combine(_directory, "blocked");
        File.WriteAllText(blocker, "keep");
        var result = new UnexpectedErrorReporter(new MinimalWriter(), blocker).Report(new InvalidOperationException("original"), "Failure");
        result.DumpStatus.Should().Be("Failed");
        result.DumpCreated.Should().BeFalse();
        result.MetadataPath.Should().BeNull();
        File.ReadAllText(blocker).Should().Be("keep");
    }

    [Fact]
    public void Retention_CountBudget_KeepsFiveNewestOwnedIncidents()
    {
        for (int i = 0; i < 8; i++)
        {
            string path = OwnedIncident(Guid.NewGuid());
            File.SetLastWriteTimeUtc(Path.Combine(path, "run.json"), DateTime.UtcNow.AddMinutes(i - 20));
        }
        IncidentRetention.Prune(_directory);
        Directory.GetDirectories(_directory).Should().HaveCount(5);
    }

    [Fact]
    public void Retention_NormalRunsDoNotEvictRecentCrashEvidence()
    {
        string crash = OwnedIncident(Guid.NewGuid());
        File.WriteAllText(Path.Combine(crash, "exception.json"), "original evidence");
        File.SetLastWriteTimeUtc(Path.Combine(crash, "run.json"), DateTime.UtcNow.AddHours(-1));
        for (int i = 0; i < 9; i++)
        {
            string normal = OwnedIncident(Guid.NewGuid());
            File.WriteAllText(Path.Combine(normal, "completed.json"), "{}");
        }
        IncidentRetention.Prune(_directory);
        File.ReadAllText(Path.Combine(crash, "exception.json")).Should().Be("original evidence");
        Directory.GetDirectories(_directory).Should().ContainSingle();
    }

    [Fact]
    public void Retention_LockedDumpPreservesOwnershipAndCanBeRetried()
    {
        string incident = OwnedIncident(Guid.NewGuid());
        File.WriteAllText(Path.Combine(incident, "capture.json"), "{}");
        File.WriteAllText(Path.Combine(incident, "process.dmp"), "locked dump");
        File.SetLastWriteTimeUtc(Path.Combine(incident, "run.json"), DateTime.UtcNow.AddDays(-20));
        using (var locked = new FileStream(Path.Combine(incident, "process.dmp"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            IncidentRetention.Prune(_directory);
            File.Exists(Path.Combine(incident, "run.json")).Should().BeTrue();
            File.Exists(Path.Combine(incident, "active.lease")).Should().BeTrue();
            IncidentRetention.FindInterrupted(_directory).Should().ContainSingle();
        }
        IncidentRetention.Prune(_directory);
        Directory.Exists(incident).Should().BeFalse();
    }

    [Fact]
    public void Retention_ActiveRunsDoNotEvictFiveCompletedIncidents()
    {
        var completed = Enumerable.Range(0, 5).Select(_ => OwnedIncident(Guid.NewGuid())).ToArray();
        foreach (string incident in completed)
        {
            File.WriteAllText(Path.Combine(incident, "exception.json"), "{}");
            File.WriteAllText(Path.Combine(incident, "completed.json"), "{}");
        }
        string active = OwnedIncident(Guid.NewGuid());
        using var lease = new FileStream(Path.Combine(active, "active.lease"), FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
        IncidentRetention.Prune(_directory);
        Directory.GetDirectories(_directory).Should().HaveCount(6);
    }

    [Fact]
    public void RecoveryAndRetention_DoNotFollowLinkedIncidentDirectories()
    {
        string outside = Path.Combine(_directory, "external");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "user-file.txt"), "keep");
        string link = Path.Combine(_directory, Guid.NewGuid().ToString("N"));
        // Junction creation does not require the symbolic-link privilege on Windows.
        string script = Path.Combine(_directory, "junction.ps1");
        File.WriteAllText(script, "param($Link, $Target)\n$ErrorActionPreference='Stop'\nNew-Item -ItemType Junction -Path $Link -Target $Target | Out-Null");
        var info = new System.Diagnostics.ProcessStartInfo("pwsh") { UseShellExecute = false, CreateNoWindow = true };
        foreach (string argument in new[] { "-NoProfile", "-File", script, "-Link", link, "-Target", outside }) info.ArgumentList.Add(argument);
        using (var process = System.Diagnostics.Process.Start(info)!)
        {
            if (!process.WaitForExit(10000)) { process.Kill(); throw new TimeoutException("Junction setup timed out."); }
            process.ExitCode.Should().Be(0);
        }
        try
        {
            IncidentRetention.FindInterrupted(_directory).Should().BeEmpty();
            IncidentRetention.Prune(_directory);
            File.ReadAllText(Path.Combine(outside, "user-file.txt")).Should().Be("keep");
        }
        finally { Directory.Delete(link); }
    }

    private sealed class CallbackWriter(Action<string> callback) : ICrashDumpWriter
    { public void Write(string path) => callback(path); }
    private sealed class BrokenTextWriter : StringWriter
    { public override void WriteLine(string? value) => throw new IOException("synthetic full stderr"); }

    private string OwnedIncident(Guid id)
    {
        string path = Path.Combine(_directory, id.ToString("N"));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "run.json"), "{\"Owner\":\"SqlXmlAnalyzer\",\"Protocol\":1}");
        File.WriteAllText(Path.Combine(path, "active.lease"), "");
        return path;
    }

    private sealed class MinimalWriter : ICrashDumpWriter
    {
        public int Calls;
        public void Write(string path)
        {
            Calls++;
            using var writer = new BinaryWriter(File.Create(path));
            writer.Write(0x504d444dU); writer.Write(0x0000a793U); writer.Write(1U); writer.Write(32U);
            writer.Write(new byte[16]); writer.Write(0U); writer.Write(0U); writer.Write(44U);
        }
    }

    public void Dispose() { Logger.Shutdown(); Directory.Delete(_directory, true); }
}
