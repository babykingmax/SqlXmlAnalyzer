using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Services;

// Called on the UI dispatcher; continuations keep that context for the publication step.
internal sealed class ExternalPlanOpenService
{
    private readonly AnalysisSessionCoordinator _sessions;
    private readonly Func<string, CancellationToken, Task<XDocument>> _parse;
    private readonly IUnexpectedErrorReporter? _reporter;
    private long _aVersion, _bVersion;

    public ExternalPlanOpenService(AnalysisSessionCoordinator sessions,
        Func<string, CancellationToken, Task<XDocument>>? parse = null, IUnexpectedErrorReporter? reporter = null)
    {
        _sessions = sessions;
        _parse = parse ?? ((xml, token) => Task.Run(() => SafeXmlHelper.ParseSafe(xml), token));
        _reporter = reporter;
    }

    public async Task OpenAsync(string xml, string name, Func<XDocument, string, long, CancellationToken, Task> analyze)
    {
        // Register before the first await, so a newer file/import also supersedes parsing.
        var session = _sessions.Begin(AnalysisDocumentKind.ExecutionPlanXml);
        using var operation = LogContext.Push(operationId: session.OperationId, module: "ExternalPlan.Open");
        try
        {
            _sessions.Report(session.RequestId, AnalysisOperationState.Parsing);
            var document = await _parse(xml, session.Token);
            if (!_sessions.IsCurrent(session.RequestId))
            {
                Logger.Event(LogLevel.Debug, "EXTERNAL_PLAN_SUPERSEDED", "已忽略被替代的计划解析结果。");
                return;
            }
            session.Token.ThrowIfCancellationRequested();
            await analyze(document, name, session.RequestId, session.Token);
        }
        catch (Exception exception)
        {
            // Fail records unexpected late errors with the old OperationId but cannot
            // replace the current session's state. It uses the shared minidump boundary.
            _sessions.Fail(session.RequestId, exception);
        }
    }

    public async Task SetComparisonAsync(string xml, string target, Action<XDocument> publish,
        Func<bool> canPublish, Action<string> reportFailure)
    {
        if (target is not ("A" or "B")) throw new ArgumentException("Unknown comparison target.", nameof(target));
        long version = target == "A" ? ++_aVersion : ++_bVersion;
        bool IsCurrent() => version == (target == "A" ? _aVersion : _bVersion) && canPublish();
        using var operation = LogContext.BeginOperation("ExternalPlan.Comparison");
        Logger.Event(LogLevel.Debug, "EXTERNAL_PLAN_COMPARISON_START", $"Target={target}");
        try
        {
            var document = await _parse(xml, CancellationToken.None);
            if (IsCurrent()) publish(document);
            else Logger.Event(LogLevel.Debug, "EXTERNAL_PLAN_SUPERSEDED", "已忽略被替代的比较计划。");
        }
        catch (Exception exception)
        {
            string detail = ExceptionPolicy.Describe(exception, "ExternalPlan.Comparison", _reporter);
            if (IsCurrent()) reportFailure(detail);
        }
    }
}
