using System.IO;
using System.Reflection;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Tests.Diagnostics;

public sealed class ReliabilityLogHardeningTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-log-hardening-" + Guid.NewGuid().ToString("N"));

    public ReliabilityLogHardeningTests()
    {
        Directory.CreateDirectory(_root);
        Logger.Shutdown();
    }

    [Theory]
    [InlineData(LogLevel.Error, "ERROR")]
    [InlineData(LogLevel.Critical, "CRITICAL")]
    public void Logger_WhenLockTimesOut_PersistsOriginalEventIdentityAndSafeSummary(LogLevel level, string tag)
    {
        object gate = typeof(Logger).GetField("_lock", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var owner = new Thread(() => { lock (gate) { entered.Set(); release.Wait(); } }) { IsBackground = true };
        string? originalTemp = Environment.GetEnvironmentVariable("TMP");
        var originalError = Console.Error;
        using var output = new StringWriter();
        Guid operationId = Guid.NewGuid();
        Guid incidentId = Guid.NewGuid();
        owner.Start();
        try
        {
            entered.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
            Environment.SetEnvironmentVariable("TMP", _root);
            Console.SetError(output);
            using var identity = LogContext.Push(operationId, incidentId, "Hardening.Log");
            Logger.Event(level, "ORIGINAL_FAILURE", "original failure password=must-never-persist",
                new InvalidOperationException("original exception"));

            string path = Path.Combine(_root, "SqlXmlAnalyzer", "emergency", $"emergency-{Environment.ProcessId}.txt");
            string text = File.ReadAllText(path);
            text.Should().Contain($"[{tag}]").And.Contain("EventId=ORIGINAL_FAILURE")
                .And.Contain($"OperationId={operationId:D}").And.Contain($"IncidentId={incidentId:D}")
                .And.Contain("Module=Hardening.Log").And.Contain("original failure")
                .And.Contain("InvalidOperationException: original exception")
                .And.Contain("LOG_LOCK_UNAVAILABLE").And.NotContain("must-never-persist");
        }
        finally
        {
            release.Set();
            owner.Join();
            Console.SetError(originalError);
            Environment.SetEnvironmentVariable("TMP", originalTemp);
        }
    }

    [Fact]
    public async Task Logger_WhenStderrBlocks_PersistsRecordBeforeCallingStderr()
    {
        string path = Path.Combine(_root, "file-first.log");
        Logger.Initialize(customLogFilePath: path);
        using var blocked = new BlockingWriter();
        var originalError = Console.Error;
        Task? write = null;
        try
        {
            Console.SetError(blocked);
            write = Task.Run(() => Logger.Critical("file-first-fatal"));
            blocked.Entered.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
            ReadActiveLog(path).Should().Contain("file-first-fatal");
        }
        finally
        {
            blocked.Release.Set();
            try { if (write != null) await write.WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { Console.SetError(originalError); }
        }
    }

    [Fact]
    public async Task Logger_WhenStderrNeverReturns_AllCallsFinishAndPersistTheirRecords()
    {
        string path = Path.Combine(_root, "blocked-stderr.log");
        Logger.Initialize(customLogFilePath: path);
        using var blocked = new BlockingWriter();
        var originalError = Console.Error;
        Task? write = null;
        try
        {
            Console.SetError(blocked);
            write = Task.Run(() =>
            {
                Logger.Error("first-blocked-error");
                Logger.Critical("second-blocked-fatal");
                Logger.Flush();
            });
            blocked.Entered.Wait(TimeSpan.FromSeconds(2)).Should().BeTrue();
            await write.WaitAsync(TimeSpan.FromSeconds(2));
            ReadActiveLog(path).Should().Contain("first-blocked-error").And.Contain("second-blocked-fatal");
            blocked.WriteCount.Should().Be(1, "a stalled stderr worker must not cause more writers to accumulate");
        }
        finally
        {
            blocked.Release.Set();
            try { if (write != null) await write.WaitAsync(TimeSpan.FromSeconds(3)); }
            finally { Console.SetError(originalError); }
        }
    }

    [Fact]
    public void Logger_WhenNoPrimarySinkCanWrite_PersistsOriginalCriticalInEmergencyFile()
    {
        string? originalTemp = Environment.GetEnvironmentVariable("TMP");
        var originalError = Console.Error;
        Guid operationId = Guid.NewGuid();
        try
        {
            Environment.SetEnvironmentVariable("TMP", _root);
            Console.SetError(new BrokenWriter());
            Logger.Initialize(enableFileLogging: false);
            using var identity = LogContext.Push(operationId, module: "Unavailable.Sinks");
            Logger.Event(LogLevel.Critical, "ORIGINAL_SINKLESS_FATAL", "original sinkless failure");
            string path = Path.Combine(_root, "SqlXmlAnalyzer", "emergency", $"emergency-{Environment.ProcessId}.txt");
            File.ReadAllText(path).Should().Contain("[CRITICAL]").And.Contain("EventId=ORIGINAL_SINKLESS_FATAL")
                .And.Contain($"OperationId={operationId:D}").And.Contain("original sinkless failure");
        }
        finally
        {
            Console.SetError(originalError);
            Environment.SetEnvironmentVariable("TMP", originalTemp);
        }
    }

    [Fact]
    public void Logger_WhenStderrThrows_ContinuesWithReplacementWriter()
    {
        var originalError = Console.Error;
        using var recovered = new StringWriter();
        try
        {
            Logger.Initialize(customLogFilePath: Path.Combine(_root, "recovered-stderr.log"));
            Console.SetError(new BrokenWriter());
            Logger.Error("failed output writer");
            Console.SetError(recovered);
            Logger.Critical("replacement writer works");
            recovered.ToString().Should().Contain("replacement writer works");
        }
        finally { Console.SetError(originalError); }
    }

    private static string ReadActiveLog(string path)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
        return reader.ReadToEnd();
    }

    private sealed class BlockingWriter : StringWriter
    {
        public ManualResetEventSlim Entered { get; } = new();
        public ManualResetEventSlim Release { get; } = new();
        private int _writeCount;
        public int WriteCount => Volatile.Read(ref _writeCount);

        public override void WriteLine(string? value)
        {
            Interlocked.Increment(ref _writeCount);
            Entered.Set();
            Release.Wait();
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing) Release.Set();
            base.Dispose(disposing);
        }
    }

    private sealed class BrokenWriter : StringWriter
    {
        public override void WriteLine(string? value) => throw new IOException("stderr unavailable");
    }

    public void Dispose()
    {
        Logger.Shutdown();
        Directory.Delete(_root, true);
    }
}
