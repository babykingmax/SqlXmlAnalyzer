namespace SqlXmlAnalyzer.Core.Diagnostics;

/// <summary>Immutable, async-flowing context. Only allowlisted identity fields enter ordinary logs.</summary>
public sealed record LogIdentity(Guid? OperationId, Guid? IncidentId, string Module);

public static class LogContext
{
    private static readonly AsyncLocal<LogIdentity?> Ambient = new();
    public static LogIdentity Current => Ambient.Value ?? new(null, null, "Application");

    public static IDisposable BeginOperation(string module) => Push(Guid.NewGuid(), null, module);

    public static IDisposable Push(Guid? operationId = null, Guid? incidentId = null, string? module = null)
    {
        var before = Ambient.Value;
        var current = Current;
        Ambient.Value = new(operationId ?? current.OperationId, incidentId ?? current.IncidentId,
            module == null ? current.Module : Identifier(module));
        return new Scope(before);
    }

    public static string Identifier(string value) => new(value.Take(128)
        .Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());

    private sealed class Scope(LogIdentity? before) : IDisposable
    {
        private bool _disposed;
        public void Dispose()
        {
            if (_disposed) return;
            Ambient.Value = before;
            _disposed = true;
        }
    }
}
