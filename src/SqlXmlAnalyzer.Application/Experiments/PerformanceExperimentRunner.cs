using System.Collections.Immutable;
using Microsoft.Data.SqlClient;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Application.Services;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Application.Experiments;

public sealed class PerformanceExperimentRunner(IExperimentSessionFactory factory) : IPerformanceExperimentRunner
{
    private int _running;
    private bool _cleanupUncertain;

    public async Task<ExperimentReport> RunAsync(EvidenceConnection connection, ExperimentDefinition definition,
        IProgress<ExperimentProgress>? progress = null, CancellationToken token = default)
    {
        if (Interlocked.Exchange(ref _running, 1) != 0) throw new InvalidDataException("EXPERIMENT_ALREADY_RUNNING");
        try
        {
            if (_cleanupUncertain) throw new InvalidDataException("EXPERIMENT_CLEANUP_UNCERTAIN：请由管理员确认服务器请求结束后重新打开实验窗口。");
            ExperimentValidation.Validate(definition);
            var schedule = ExperimentValidation.Schedule(definition);
            var samples = schedule.Select(e => new ExperimentSample(e, ExperimentSampleStatus.NotRun, Messages: [])).ToArray();
            var notices = ImmutableArray.CreateBuilder<string>();
            var started = DateTimeOffset.UtcNow;
            var state = ExperimentState.Validating;
            IExperimentSession? session = null;
            using var operation = LogContext.BeginOperation("Experiment.Run");
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(definition.TotalTimeoutSeconds));
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
            int index = 0;
            long retainedEvidenceCharacters = 0;
            void Report() => progress?.Report(new(state, samples.Count(s => s.Status != ExperimentSampleStatus.NotRun), samples.Length));
            try
            {
                Report();
                session = await factory.OpenAsync(connection, definition, linked.Token).ConfigureAwait(false);
                state = ExperimentState.Ready; Report();
                foreach (var entry in schedule)
                {
                    index = entry.Sequence;
                    linked.Token.ThrowIfCancellationRequested();
                    state = entry.Mode == ExperimentMode.Warmup ? ExperimentState.WarmingUp : ExperimentState.Running; Report();
                    var before = await session.ObserveAsync(linked.Token).ConfigureAwait(false);
                    if (before.Target != definition.Target) throw new InvalidDataException("EXPERIMENT_TARGET_CHANGED");
                    Logger.Event(LogLevel.Debug, "EXPERIMENT_SAMPLE_START", $"Sequence={index};Mode={entry.Mode};Candidate={entry.Candidate}");
                    var sample = await session.ExecuteAsync(entry, linked.Token).ConfigureAwait(false);
                    long characters = sample.Messages.Sum(message => (long)message.Length) + (sample.ActualPlan?.Length ?? 0);
                    if (characters > ExperimentArchive.MaximumEvidenceCharacters - retainedEvidenceCharacters)
                    {
                        // Keep all earlier evidence intact. Do not retain a truncated XML document,
                        // or label this sample Completed after omitting its raw evidence.
                        samples[index] = sample with
                        {
                            Before = before,
                            Status = sample.Status == ExperimentSampleStatus.Completed ? ExperimentSampleStatus.BudgetExceeded : sample.Status,
                            ActualPlan = null, Messages = [], MessagesTruncated = true,
                            ErrorCode = sample.ErrorCode ?? "EXPERIMENT_ARCHIVE_BUDGET"
                        };
                        notices.Add("EXPERIMENT_ARCHIVE_BUDGET：累计证据达到档案预算；当前样本的原始消息及计划未保留，后续样本未执行。");
                        Logger.Event(LogLevel.Error, "EXPERIMENT_ARCHIVE_BUDGET", $"Sequence={index};RetainedCharacters={retainedEvidenceCharacters}");
                        break;
                    }
                    retainedEvidenceCharacters += characters;
                    samples[index] = sample with { Before = before };
                    if (sample.Status != ExperimentSampleStatus.Completed || !sample.FullyConsumed || !sample.CleanupConfirmed)
                    {
                        if (budget.IsCancellationRequested && !token.IsCancellationRequested)
                        {
                            samples[index] = samples[index] with { Status = ExperimentSampleStatus.Timeout, ErrorCode = "EXPERIMENT_TOTAL_TIMEOUT" };
                            Logger.Event(LogLevel.Error, "EXPERIMENT_TOTAL_TIMEOUT", "受控实验总时间预算已耗尽。");
                        }
                        break;
                    }
                    var after = await session.ObserveAsync(linked.Token).ConfigureAwait(false);
                    samples[index] = samples[index] with { After = after };
                    if (after != before) { notices.Add("EXPERIMENT_ENVIRONMENT_CHANGED"); break; }
                    Report();
                }
            }
            catch (Exception ex)
            {
                string code = ExperimentErrors.Record(ex, token.IsCancellationRequested, budget.IsCancellationRequested);
                notices.Add(code);
                if (index < samples.Length && samples[index].Status == ExperimentSampleStatus.NotRun)
                    samples[index] = samples[index] with { Status = ExperimentErrors.Status(ex, token.IsCancellationRequested), ErrorCode = code, StartedUtc = DateTimeOffset.UtcNow, FinishedUtc = DateTimeOffset.UtcNow };
                else if (index < samples.Length && samples[index].Status == ExperimentSampleStatus.Completed)
                    samples[index] = samples[index] with { Status = ExperimentErrors.Status(ex, token.IsCancellationRequested), ErrorCode = code };
            }
            finally
            {
                if (session != null)
                {
                    bool cleaned = false;
                    try { cleaned = await session.StopAndConfirmAsync().ConfigureAwait(false); }
                    catch (Exception ex) { notices.Add(ExperimentErrors.Record(ex)); }
                    try { await session.DisposeAsync().ConfigureAwait(false); }
                    catch (Exception ex) { cleaned = false; notices.Add(ExperimentErrors.Record(ex)); }
                    if (!cleaned)
                    {
                        _cleanupUncertain = true; notices.Add("EXPERIMENT_CLEANUP_UNCERTAIN");
                        samples[index] = samples[index] with { Status = ExperimentSampleStatus.CleanupUncertain, CleanupConfirmed = false, ErrorCode = "EXPERIMENT_CLEANUP_UNCERTAIN" };
                        Logger.Event(LogLevel.Error, "EXPERIMENT_CLEANUP_UNCERTAIN", "已阻止后续测量；需要核实服务器会话。");
                    }
                }
            }
            state = token.IsCancellationRequested ? ExperimentState.Canceled
                : samples.All(s => s.Status == ExperimentSampleStatus.Completed) && notices.Count == 0 ? ExperimentState.Completed
                : samples.Any(s => s.Status == ExperimentSampleStatus.Completed) ? ExperimentState.Partial : ExperimentState.Failed;
            Report();
            Logger.Event(state == ExperimentState.Completed ? LogLevel.Debug : LogLevel.Warning, "EXPERIMENT_FINISHED", $"State={state};Samples={samples.Length}");
            return new(Guid.NewGuid(), definition, ExperimentValidation.DefinitionHash(definition), ExperimentValidation.Hash(definition.A.Sql),
                ExperimentValidation.Hash(definition.B.Sql), started, DateTimeOffset.UtcNow, state, samples.ToImmutableArray(), notices.ToImmutable());
        }
        finally { Volatile.Write(ref _running, 0); }
    }
}

public static class ExperimentErrors
{
    internal static ExperimentSampleStatus Status(Exception ex, bool userCanceled = false) => userCanceled ? ExperimentSampleStatus.Canceled : ex switch
    {
        OperationBudgetExceededException => ExperimentSampleStatus.BudgetExceeded,
        TimeoutException or OperationCanceledException => ExperimentSampleStatus.Timeout,
        SqlException { Number: -2 } => ExperimentSampleStatus.Timeout,
        _ => ExperimentSampleStatus.Failed
    };
    public static string Record(Exception ex, bool canceled = false, bool timedOut = false)
    {
        string code = canceled ? "EXPERIMENT_CANCELED" : timedOut ? "EXPERIMENT_TOTAL_TIMEOUT" : ex switch
        {
            OperationBudgetExceededException => "EXPERIMENT_RESULT_BUDGET",
            TimeoutException or OperationCanceledException => "EXPERIMENT_TIMEOUT",
            InvalidDataException => "EXPERIMENT_VALIDATION_FAILED",
            SqlException sql => $"EXPERIMENT_SQL_{sql.Number}",
            _ => "EXPERIMENT_FAILED"
        };
        // SQL error messages can contain statement text and parameter values. Log only the code.
        Logger.Event(canceled ? LogLevel.Debug : LogLevel.Error, code, "受控实验操作结束或失败。");
        bool expectedSql = ex is SqlException sqlError && (sqlError.Class < 20 || !SqlFailurePolicy.Classify(sqlError.Number).RequiresDump);
        if (!ExceptionPolicy.IsExpected(ex) && !expectedSql) ExceptionPolicy.Capture(ex, "Experiment.Run");
        return code;
    }
}
