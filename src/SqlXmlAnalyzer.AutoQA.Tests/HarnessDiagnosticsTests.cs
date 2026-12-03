using System.ComponentModel;
using System.Text.Json;
using SqlXmlAnalyzer;
using SqlXmlAnalyzer.UiTests;
using Xunit;

namespace SqlXmlAnalyzer.AutoQA.Tests;

public sealed class HarnessDiagnosticsTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "AutoQA-dump-tests", Guid.NewGuid().ToString("N"));
    public HarnessDiagnosticsTests() => Directory.CreateDirectory(_directory);
    public void Dispose() => Directory.Delete(_directory, true);

    [Theory]
    [InlineData(LogLevel.Error)]
    [InlineData(LogLevel.Critical)]
    public void Log_RequiredSeverityAlwaysEnabled(LogLevel level) => Assert.True(HarnessLog.Enabled(level));
    [Theory]
    [InlineData(LogLevel.Debug)]
    [InlineData(LogLevel.Warning)]
    public void Log_LowSeverityUsesExecutorConfiguration(LogLevel level)
        => Assert.Equal(HarnessLog.Configuration == "Debug", HarnessLog.Enabled(level));
    [Theory]
    [InlineData(LogLevel.Info)]
    [InlineData(LogLevel.Verbose)]
    [InlineData(LogLevel.None)]
    public void Log_DoesNotIntroduceAdditionalLevels(LogLevel level) => Assert.False(HarnessLog.Enabled(level));

    [Fact]
    public void Handshake_AcceptsExactProcessStartHelperAndCore()
    {
        var core = Guid.NewGuid();
        HarnessDumpValidation.Handshake(JsonSerializer.Serialize(new { Protocol = 1, ProcessId = 42, StartTicks = 100L,
            HelperProcessId = 43, CoreModuleId = core }), 42, 100, 43, core);
    }
    [Theory]
    [InlineData("protocol")]
    [InlineData("pid")]
    [InlineData("start")]
    [InlineData("helper")]
    [InlineData("core")]
    public void Handshake_RejectsWrongIdentity(string field)
    {
        var core = Guid.NewGuid();
        string json = JsonSerializer.Serialize(new { Protocol = field == "protocol" ? 2 : 1,
            ProcessId = field == "pid" ? 44 : 42, StartTicks = field == "start" ? 101L : 100L,
            HelperProcessId = field == "helper" ? 45 : 43, CoreModuleId = field == "core" ? Guid.NewGuid() : core });
        Assert.Throws<InvalidDataException>(() => HarnessDumpValidation.Handshake(json, 42, 100, 43, core));
    }
    [Fact]
    public void Failures_DistinguishAccessDiskAndTimeout()
    {
        Assert.Equal("AccessDenied", HarnessDumpValidation.FailureKind(new UnauthorizedAccessException()));
        Assert.Equal("AccessDenied", HarnessDumpValidation.FailureKind(new Win32Exception(5)));
        Assert.Equal("DiskFull", HarnessDumpValidation.FailureKind(new Win32Exception(112)));
        Assert.Equal("DiskFull", HarnessDumpValidation.FailureKind(new IOException("full", unchecked((int)0x80070070))));
        Assert.Equal("TimedOut", HarnessDumpValidation.FailureKind(new TimeoutException()));
    }
    [Fact]
    public void Collect_NoCrashDoesNotProduceCapturedClaim()
        => Assert.Equal("NotRequested", HarnessDumpValidation.Collect(_directory, 42, DateTimeOffset.UtcNow.AddMinutes(1), false).Status);
    [Theory]
    [InlineData("TimedOut")]
    [InlineData("Failed")]
    public void Collect_HelperFailurePreservesFailureStatus(string status)
    {
        Metadata(status);
        var actual = HarnessDumpValidation.Collect(_directory, 42, DateTimeOffset.UtcNow.AddMinutes(1), false);
        Assert.Equal(status, actual.Status); Assert.Null(actual.Path); Assert.Null(actual.SHA256);
    }
    [Fact]
    public void Collect_DeadlineNeverAcceptsLateDump()
    {
        Metadata(); ValidDump();
        var actual = HarnessDumpValidation.Collect(_directory, 42, DateTimeOffset.UtcNow.AddMinutes(1), true);
        Assert.Equal("TimedOut", actual.Status); Assert.Null(actual.Path);
    }
    [Theory]
    [InlineData("pid")]
    [InlineData("incident")]
    [InlineData("deadline")]
    public void Collect_WrongCaptureIdentityCannotPass(string change)
    {
        Metadata(processId: change == "pid" ? 43 : 42, incident: change == "incident" ? Guid.NewGuid() : null);
        ValidDump();
        Assert.Equal("Failed", HarnessDumpValidation.Collect(_directory, 42,
            change == "deadline" ? DateTimeOffset.UtcNow.AddMinutes(-1) : DateTimeOffset.UtcNow.AddMinutes(1), false).Status);
    }
    [Theory]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("header")]
    [InlineData("directory")]
    [InlineData("truncated")]
    [InlineData("context")]
    public void Collect_IncompleteDumpNeverPublished(string damage)
    {
        Metadata();
        if (damage != "missing")
        {
            string path = ValidDump();
            if (damage == "partial") File.Move(path, path + ".partial");
            else
            {
                using var stream = File.OpenWrite(path); using var writer = new BinaryWriter(stream);
                if (damage == "header") writer.Write(0);
                if (damage == "directory") { stream.Position = 12; writer.Write(uint.MaxValue); }
                if (damage == "truncated") stream.SetLength(70);
                if (damage == "context") { stream.Position = 56; writer.Write(99u); }
            }
        }
        var actual = HarnessDumpValidation.Collect(_directory, 42, DateTimeOffset.UtcNow.AddMinutes(1), false);
        Assert.Equal("Failed", actual.Status); Assert.Null(actual.Path); Assert.Null(actual.SHA256);
    }
    [Fact]
    public void Collect_ValidDirectoryAndContextGetsHashButDoesNotClaimCdbValidation()
    {
        Metadata(); string path = ValidDump();
        var actual = HarnessDumpValidation.Collect(_directory, 42, DateTimeOffset.UtcNow.AddMinutes(1), false);
        Assert.Equal("Captured", actual.Status); Assert.Equal(EvidenceBundle.Hash(path), actual.SHA256);
    }
    private void Metadata(string status = "Captured", int processId = 42, Guid? incident = null)
        => File.WriteAllText(Path.Combine(_directory, "capture.json"), JsonSerializer.Serialize(new { DumpStatus = status,
            ProcessId = processId, IncidentId = incident ?? Guid.ParseExact(Path.GetFileName(_directory), "N"),
            CompletedUtc = DateTimeOffset.UtcNow, Failure = "synthetic" }));
    private string ValidDump()
    {
        string path = Path.Combine(_directory, "process.dmp");
        using var stream = File.Create(path); using var writer = new BinaryWriter(stream);
        writer.Write(0x504d444du); writer.Write(0xa793u); writer.Write(3u); writer.Write(32u);
        writer.Write(new byte[16]);
        foreach (uint type in new uint[] { 3, 4, 6 }) { writer.Write(type); writer.Write(4u); writer.Write(68u); }
        writer.Write(1u); return path;
    }
}
