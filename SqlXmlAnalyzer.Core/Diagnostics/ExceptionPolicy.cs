namespace SqlXmlAnalyzer.Core.Diagnostics;

public static class ExceptionPolicy
{
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Exception, object> ExpectedReports = new();
    // Expected input, storage, permissions and cancellation failures do not require a process dump.
    public static bool IsExpected(Exception exception) => exception is
        OperationCanceledException or IOException or InvalidDataException or UnauthorizedAccessException or
        System.Xml.XmlException or System.Text.DecoderFallbackException or System.Text.EncoderFallbackException or TimeoutException;

    public static string Describe(Exception exception, string operation, IUnexpectedErrorReporter? reporter = null)
    {
        if (IsExpected(exception))
        {
            var marker = new object();
            if (ReferenceEquals(ExpectedReports.GetValue(exception, _ => marker), marker))
            {
                var failure = OperationFailureClassifier.Classify(exception, writingOutput: operation.Contains("Save", StringComparison.OrdinalIgnoreCase) || operation.Contains("Write", StringComparison.OrdinalIgnoreCase));
                Logger.Event(exception is OperationCanceledException ? LogLevel.Debug : LogLevel.Error, failure.Code, $"操作失败：{LogContext.Identifier(operation)}", exception);
            }
            return SafeLogText.Clean(Message(exception));
        }
        return $"{SafeLogText.Clean(Message(exception))}；{Capture(exception, operation, reporter).Summary}";
    }

    public static UnexpectedErrorReport Fatal(Exception exception, string operation, IUnexpectedErrorReporter? reporter = null)
    {
        // The termination boundary overrides any expected-type classification.
        bool before = UnexpectedErrorReporter.Terminating.Value;
        UnexpectedErrorReporter.Terminating.Value = true;
        try
        {
            var report = Capture(exception, operation, reporter);
            using var context = LogContext.Push(incidentId: report.IncidentId);
            Logger.Event(LogLevel.Critical, "PROCESS_TERMINATING", "应用无法安全继续，正在终止。");
            return report;
        }
        finally { UnexpectedErrorReporter.Terminating.Value = before; }
    }

    public static UnexpectedErrorReport Capture(Exception exception, string operation, IUnexpectedErrorReporter? reporter = null)
    {
        try { return (reporter ?? UnexpectedErrorReporter.Shared).Report(exception, operation); }
        catch (Exception captureError)
        {
            // Even a custom diagnostic provider must not destroy the primary error or commit state.
            EmergencyLog.Write("REPORTER_FAILED");
            Logger.Event(UnexpectedErrorReporter.Terminating.Value ? LogLevel.Critical : LogLevel.Error,
                "REPORTER_FAILED", $"未知异常：{LogContext.Identifier(operation)}", exception);
            var result = new UnexpectedErrorReport(null, null, $"诊断组件失败：{SafeLogText.Clean(Message(captureError))}");
            Logger.Error(result.Summary);
            return result;
        }
    }

    public static string Message(Exception exception)
    {
        try { return exception.Message; }
        catch { return exception.GetType().FullName ?? "Exception"; }
    }

    public static string Details(Exception exception)
    {
        try { return exception.ToString(); }
        catch { return $"{exception.GetType().FullName}: {Message(exception)} (exception formatting failed)"; }
    }
}
