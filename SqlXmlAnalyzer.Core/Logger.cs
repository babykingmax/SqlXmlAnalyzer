using System;
using System.IO;
using System.Text;
using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer
{
    public enum LogLevel { Debug = 0, Verbose = 1, Info = 2, Warning = 3, Error = 4, Critical = 5, None = 6 }

    /// <summary>Shared file/stderr logger. Release builds cannot enable diagnostics below Error.</summary>
    public static class Logger
    {
        public static bool IsDebugMode { get; } =
#if DEBUG
            true;
#else
            false;
#endif
        public static bool IsReleaseMode => !IsDebugMode;
        public static LogLevel MinimumLogLevel { get; private set; } = IsDebugMode ? LogLevel.Debug : LogLevel.Error;
        public static bool VerboseMode => IsEnabled(LogLevel.Debug);
        public static bool FileLoggingEnabled { get; private set; }
        public static string? LogFilePath { get; private set; }
        public static string? CustomLogFilePath { get; private set; }
        private static LogStorage? _fileWriter;
        private static readonly object _lock = new();
        private static bool _initialized;
        private static int _sinkFailureReported;

        public static string GetDefaultLogDirectory() => Path.Combine(
            Core.Configuration.ApplicationDataPaths.Root, "log");

        /// <summary>Returns the active file's directory, or the default before a file is available. Does not initialize logging.</summary>
        public static string GetLogDirectory()
        {
            string? path = LogFilePath;
            return path != null ? Path.GetDirectoryName(path)! : GetDefaultLogDirectory();
        }

        public static void Initialize(bool forceVerbose = false, LogLevel? logLevel = null,
            string? customLogFilePath = null, bool enableFileLogging = true, LogStorageOptions? storageOptions = null)
        {
            if (!Monitor.TryEnter(_lock, 250)) { EmergencyLog.Write("LOG_INIT_LOCK_UNAVAILABLE"); return; }
            try
            {
                if (_initialized) return;
                // Legacy verbose/info calls are diagnostic information and use the DEBUG tag.
                // Retain the legacy arguments for source compatibility. They cannot suppress
                // required errors/fatal events or enable Debug/Warning in a Release build.
                MinimumLogLevel = IsDebugMode ? LogLevel.Debug : LogLevel.Error;
                CustomLogFilePath = customLogFilePath;
                if (enableFileLogging)
                {
                    try
                    {
                        _fileWriter = new LogStorage(customLogFilePath, storageOptions ?? new());
                        LogFilePath = _fileWriter.Path;
                        FileLoggingEnabled = true;
                    }
                    catch (Exception exception)
                    {
                        FileLoggingEnabled = false;
                        ReportSinkFailure(exception);
                    }
                }
                _initialized = true;
            }
            finally { Monitor.Exit(_lock); }
        }

        private static LogLevel Normalize(LogLevel level) => level is LogLevel.Info or LogLevel.Verbose ? LogLevel.Debug : level;
        public static bool IsEnabled(LogLevel level)
        {
            level = Normalize(level);
            return level != LogLevel.None && level >= MinimumLogLevel && (IsDebugMode || level >= LogLevel.Error);
        }
        private static bool ShouldLog(LogLevel level) => IsEnabled(level);

        public static void Event(LogLevel level, string eventId, string message, Exception? exception = null) =>
            Write(level, message, exception, LogContext.Identifier(eventId));

        private static void Write(LogLevel level, string message, Exception? exception = null, string? eventId = null)
        {
            level = Normalize(level);
            if (!IsEnabled(level)) return;
            string line = FormatLine(level, message, exception, eventId);
            if (!Monitor.TryEnter(_lock, TimeSpan.FromMilliseconds(250)))
            {
                EmergencyLog.WriteRecord(line, "LOG_LOCK_UNAVAILABLE");
                return;
            }
            try
            {
                if (!_initialized) Initialize();
                if (!IsEnabled(level)) return;
                // Persist before touching stderr: a redirected pipe or custom writer can block forever.
                bool persisted = false;
                try
                {
                    _fileWriter?.Write(line);
                    LogFilePath = _fileWriter?.Path;
                    FileLoggingEnabled = _fileWriter != null;
                    persisted = FileLoggingEnabled;
                }
                catch (Exception fileError)
                {
                    FileLoggingEnabled = false;
                    persisted = EmergencyLog.WriteRecord(line, "LOG_FILE_WRITE_FAILED", mirror: false);
                    ReportSinkFailure(fileError);
                }
                // Stdout remains exclusively available for CLI result documents, including JSON.
                // Normal and emergency logging share one worker with a bounded wait and no queue.
                if (!EmergencyLog.TryWriteStderr(line))
                {
                    if (!persisted) EmergencyLog.WriteRecord(line, "LOG_PRIMARY_SINKS_UNAVAILABLE", mirror: false);
                    ReportSinkFailure(null);
                }
            }
            finally { Monitor.Exit(_lock); }
        }

        private static string FormatLine(LogLevel level, string message, Exception? exception, string? eventId)
        {
            string tag = level == LogLevel.Warning ? "WARN" : level.ToString().ToUpperInvariant();
            var context = LogContext.Current;
            string version = typeof(Logger).Assembly.GetCustomAttributes(typeof(System.Reflection.AssemblyInformationalVersionAttribute), false)
                .OfType<System.Reflection.AssemblyInformationalVersionAttribute>().FirstOrDefault()?.InformationalVersion ?? "unknown";
            string line = $"[{tag}] {DateTimeOffset.UtcNow:O} SchemaVersion=1 EventId={eventId ?? "LOG_" + tag} Version={version} PID={Environment.ProcessId} Thread={Environment.CurrentManagedThreadId} Module={context.Module} OperationId={context.OperationId:D} IncidentId={context.IncidentId:D} {SafeLogText.Clean(message)}";
            if (exception != null) line += " Exception=" + SafeLogText.ExceptionSummary(exception);
            return SafeLogText.Bound(line, SafeLogText.MaximumBytes - 2);
        }

        private static void ReportSinkFailure(Exception? exception)
        {
            if (Interlocked.Exchange(ref _sinkFailureReported, 1) != 0) return;
            EmergencyLog.Write("LOG_SINK_FAILED", LogContext.Current.IncidentId);
        }

        public static void Debug(string message) => Write(LogLevel.Debug, message);
        public static void Verbose(string message) => Debug(message);
        public static void Info(string message) => Debug(message);
        public static void Warning(string message) => Write(LogLevel.Warning, message);
        public static void Error(string message) => Write(LogLevel.Error, message);
        public static void Error(string message, Exception exception) => Write(LogLevel.Error, message, exception);
        public static void Critical(string message, Exception? exception = null) => Write(LogLevel.Critical, message, exception);
        public static void LogException(string context, Exception exception)
        {
            Core.Diagnostics.ExceptionPolicy.Describe(exception, context);
        }

        public static void LogXmlElement(XElement element, string context = "", int maxDepth = 2)
        {
            if (ShouldLog(LogLevel.Debug) && element != null)
                Event(LogLevel.Debug, "XML_STRUCTURE", $"XML element={LogContext.Identifier(element.Name.LocalName)} attributes={element.Attributes().Count()} children={element.Elements().Count()}");
        }

        public static void LogRelOpDetails(XElement relOp, string title = "RelOp 详情") => LogXmlElement(relOp);
        public static void LogMissingIndex(XElement missingIndexGroup, string context = "") => LogXmlElement(missingIndexGroup);
        // ==================== 工具方法 ====================

        public static void DebugSection(string title)
        {
            if (!ShouldLog(LogLevel.Debug)) return;
            Debug($"──────────────────── [ {title} ] ────────────────────");
        }

        public static void Flush()
        {
            if (!Monitor.TryEnter(_lock, 250)) { EmergencyLog.Write("LOG_FLUSH_LOCK_UNAVAILABLE"); return; }
            try
            {
                try { _fileWriter?.Flush(); } catch (Exception exception) { ReportSinkFailure(exception); }
                EmergencyLog.FlushStderr();
            }
            finally { Monitor.Exit(_lock); }
        }

        public static void Shutdown()
        {
            if (!Monitor.TryEnter(_lock, 250)) { EmergencyLog.Write("LOG_CLOSE_LOCK_UNAVAILABLE"); return; }
            try
            {
                try { _fileWriter?.Dispose(); } catch (Exception exception) { ReportSinkFailure(exception); }
                _fileWriter = null;
                FileLoggingEnabled = false;
                LogFilePath = null;
                CustomLogFilePath = null;
                MinimumLogLevel = IsDebugMode ? LogLevel.Debug : LogLevel.Error;
                _initialized = false;
                Volatile.Write(ref _sinkFailureReported, 0);
                EmergencyLog.FlushStderr();
            }
            finally { Monitor.Exit(_lock); }
        }

        public static LogLevel ParseLogLevel(string? value) => value?.Trim().ToLowerInvariant() switch
        {
            "debug" or "d" => LogLevel.Debug,
            "verbose" or "v" => LogLevel.Verbose,
            "warning" or "warn" or "w" => LogLevel.Warning,
            "error" or "err" or "e" => LogLevel.Error,
            "critical" or "crit" or "fatal" or "c" => LogLevel.Critical,
            "none" or "off" => LogLevel.None,
            _ => LogLevel.Info
        };
    }
}
