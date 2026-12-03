using System.Collections.Immutable;
using System.Data;
using System.Text.Json;
using SqlXmlAnalyzer.Application.Collection;

namespace SqlXmlAnalyzer.Application.Experiments;

public enum ExperimentState { Draft, Validating, Ready, WarmingUp, Running, Completed, Partial, Failed, Canceled }
public enum ExperimentSampleStatus { NotRun, Completed, Failed, Timeout, Canceled, BudgetExceeded, CleanupUncertain }
public enum ExperimentMode { Warmup, Measurement, ActualPlan }
public sealed record ExperimentTarget(string Server, string Database, int DatabaseId, string DatabaseGuid, string EngineVersion, int CompatibilityLevel);
public sealed record ExperimentParameter(string Name, SqlDbType Type, JsonElement Value, int Size = 0, byte Precision = 0, byte Scale = 0);
public sealed record ExperimentParameterSet(string Name, ImmutableArray<ExperimentParameter> Values);
public sealed record ExperimentCandidate(string Name, string Sql);
public sealed record ManualIndexEvidence(string Note, EvidenceCapture Before, EvidenceCapture After);
public sealed record ExperimentDefinition(ExperimentTarget Target, string ExecutionUser, ExperimentCandidate A, ExperimentCandidate B,
    ImmutableArray<ExperimentParameterSet> Parameters)
{
    public bool TestTargetConfirmed { get; init; }
    public bool CandidatesReviewed { get; init; }
    public string DataStateDeclaration { get; init; } = "";
    public string SemanticEvidenceNote { get; init; } = "";
    public ManualIndexEvidence? ManualIndexChange { get; init; }
    public int Warmups { get; init; } = 1;
    public int Repetitions { get; init; } = 7;
    public bool CaptureActualPlans { get; init; } = true;
    public int CommandTimeoutSeconds { get; init; } = 30;
    public int TotalTimeoutSeconds { get; init; } = 600;
    public int MaximumRows { get; init; } = 10000;
    public long MaximumResultBytes { get; init; } = 4 * 1024 * 1024;
}
public sealed record ExperimentEnvironment(ExperimentTarget Target, int SessionOptions, string Language, string DateFormat,
    int DateFirst, string SchemaFingerprint, string DataStateDeclaration);
public sealed record ExperimentScheduleEntry(int Sequence, int ParameterIndex, string Candidate, int Iteration, ExperimentMode Mode);
public sealed record ExperimentMetrics(double? ClientElapsedMs, long? CpuMs, long? ServerElapsedMs, long? CompileCpuMs,
    long? CompileElapsedMs, long? LogicalReads);
public sealed record ExperimentSample(ExperimentScheduleEntry Entry, ExperimentSampleStatus Status, DateTimeOffset? StartedUtc = null,
    DateTimeOffset? FinishedUtc = null, long Rows = 0, long Bytes = 0, bool FullyConsumed = false, bool CleanupConfirmed = false,
    ExperimentMetrics? Metrics = null, ExperimentEnvironment? Before = null, ExperimentEnvironment? After = null,
    ImmutableArray<string> Messages = default, bool MessagesTruncated = false, string? ActualPlan = null, string? ErrorCode = null);
public sealed record ExperimentReport(Guid ExperimentId, ExperimentDefinition Definition, string DefinitionHash, string AHash, string BHash,
    DateTimeOffset StartedUtc, DateTimeOffset FinishedUtc, ExperimentState State, ImmutableArray<ExperimentSample> Samples,
    ImmutableArray<string> Notices)
{
    public int FormatVersion { get; init; } = 1;
    public string CollectorVersion { get; init; } = "ENH-C/1";
}
public sealed record ExperimentProgress(ExperimentState State, int Completed, int Total);
public interface IPerformanceExperimentRunner
{
    Task<ExperimentReport> RunAsync(EvidenceConnection connection, ExperimentDefinition definition,
        IProgress<ExperimentProgress>? progress = null, CancellationToken token = default);
}
public interface IExperimentSessionFactory
{
    Task<ExperimentTarget> ProbeAsync(EvidenceConnection connection, string executionUser, CancellationToken token);
    Task<IExperimentSession> OpenAsync(EvidenceConnection connection, ExperimentDefinition definition, CancellationToken token);
}
public interface IExperimentSession : IAsyncDisposable
{
    Task<ExperimentEnvironment> ObserveAsync(CancellationToken token);
    Task<ExperimentSample> ExecuteAsync(ExperimentScheduleEntry entry, CancellationToken token);
    Task<bool> StopAndConfirmAsync();
}
