using Microsoft.Extensions.Logging;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Application.Services;

/// <summary>Routes layered ILogger events through the same build policy and file sink as WPF/Core.</summary>
public sealed class ApplicationLoggerProvider(IUnexpectedErrorReporter? unexpectedErrors = null) : ILoggerProvider
{
    public ILogger CreateLogger(string categoryName) => new ApplicationLogger(categoryName, unexpectedErrors);
    public void Dispose() => Logger.Flush();

    private sealed class ApplicationLogger(string category, IUnexpectedErrorReporter? unexpectedErrors) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull
        {
            Guid? operationId = null, incidentId = null;
            if (state is IEnumerable<KeyValuePair<string, object?>> fields)
                foreach (var field in fields)
                {
                    if (field.Key == "OperationId" && Guid.TryParse(field.Value?.ToString(), out var operation)) operationId = operation;
                    if (field.Key == "IncidentId" && Guid.TryParse(field.Value?.ToString(), out var incident)) incidentId = incident;
                }
            return LogContext.Push(operationId, incidentId, category);
        }
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) =>
            logLevel != Microsoft.Extensions.Logging.LogLevel.None && Logger.IsEnabled(Map(logLevel));

        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, EventId eventId,
            TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (!IsEnabled(logLevel)) return;
            string message;
            try { message = $"{category}: {formatter(state, exception)}"; }
            catch (Exception formattingError)
            {
                // Avoid invoking the same formatter during diagnostic reporting.
                ExceptionPolicy.Describe(formattingError, "LogFormatter", unexpectedErrors);
                message = $"{category}: 日志格式化失败";
            }
            using var context = LogContext.Push(module: category);
            Logger.Event(Map(logLevel), $"PROVIDER_{eventId.Id}", message, exception);
        }

        private static SqlXmlAnalyzer.LogLevel Map(Microsoft.Extensions.Logging.LogLevel level) => level switch
        {
            Microsoft.Extensions.Logging.LogLevel.Critical => SqlXmlAnalyzer.LogLevel.Critical,
            Microsoft.Extensions.Logging.LogLevel.Error => SqlXmlAnalyzer.LogLevel.Error,
            Microsoft.Extensions.Logging.LogLevel.Warning => SqlXmlAnalyzer.LogLevel.Warning,
            _ => SqlXmlAnalyzer.LogLevel.Debug
        };
    }
}
