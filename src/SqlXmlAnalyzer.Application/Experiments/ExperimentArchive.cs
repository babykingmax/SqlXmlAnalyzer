using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace SqlXmlAnalyzer.Application.Experiments;

public static class ExperimentArchive
{
    public const int MaximumBytes = 64 * 1024 * 1024;
    internal const int MaximumEvidenceCharacters = 8 * 1024 * 1024;
    private sealed record Envelope(string Format, string Sha256, JsonElement Payload);
    public static void ValidatePlan(string xml)
    {
        if (xml.Length > 1024 * 1024) throw new InvalidDataException("EXPERIMENT_PLAN_BUDGET");
        var document = SafeXmlHelper.ParseSafe(xml);
        if (document.Root?.Name.LocalName != "ShowPlanXML" || document.Root.Name.NamespaceName != "http://schemas.microsoft.com/sqlserver/2004/07/showplan")
            throw new InvalidDataException("EXPERIMENT_PLAN_INVALID");
    }
    public static void Validate(ExperimentReport report)
    {
        if (report == null || report.FormatVersion != 1 || report.CollectorVersion != "ENH-C/1" || report.ExperimentId == Guid.Empty
            || report.FinishedUtc < report.StartedUtc || report.State is not (ExperimentState.Completed or ExperimentState.Partial or ExperimentState.Failed or ExperimentState.Canceled)
            || report.Samples.IsDefaultOrEmpty || report.Samples.Length > ExperimentValidation.MaximumSamples || report.Notices.IsDefault || report.Notices.Length > 512)
            throw new InvalidDataException("EXPERIMENT_ARCHIVE_INVALID");
        ExperimentValidation.Validate(report.Definition);
        if (report.DefinitionHash != ExperimentValidation.DefinitionHash(report.Definition) || report.AHash != ExperimentValidation.Hash(report.Definition.A.Sql)
            || report.BHash != ExperimentValidation.Hash(report.Definition.B.Sql) || !report.Samples.Select(s => s?.Entry).SequenceEqual(ExperimentValidation.Schedule(report.Definition)))
            throw new InvalidDataException("EXPERIMENT_ARCHIVE_IDENTITY_MISMATCH");
        long chars = 0;
        foreach (var sample in report.Samples)
        {
            if (!Enum.IsDefined(sample.Status) || sample.Rows < 0 || sample.Rows > report.Definition.MaximumRows + 1L || sample.Bytes < 0
                || sample.Bytes > report.Definition.MaximumResultBytes + 8192 || sample.Messages.IsDefault || sample.Messages.Length > 256
                || sample.ErrorCode?.Length > 256 || sample.Messages.Any(s => s == null) || sample.Messages.Sum(s => (long)s.Length) > 65536)
                throw new InvalidDataException("EXPERIMENT_SAMPLE_INVALID");
            chars += sample.Messages.Sum(s => (long)s.Length) + (sample.ActualPlan?.Length ?? 0);
            if (chars > MaximumEvidenceCharacters) throw new InvalidDataException("EXPERIMENT_ARCHIVE_BUDGET");
            if (sample.Status == ExperimentSampleStatus.Completed && (!sample.FullyConsumed || !sample.CleanupConfirmed || sample.Before == null || sample.After == null || sample.Metrics?.ClientElapsedMs == null
                || sample.StartedUtc == null || sample.FinishedUtc == null || sample.ErrorCode != null)) throw new InvalidDataException("EXPERIMENT_SAMPLE_INCOMPLETE");
            if (sample.StartedUtc < report.StartedUtc || sample.FinishedUtc > report.FinishedUtc || sample.FinishedUtc < sample.StartedUtc) throw new InvalidDataException("EXPERIMENT_SAMPLE_TIME_INVALID");
            foreach (var environment in new[] { sample.Before, sample.After }.Where(e => e != null))
                if (!ExperimentValidation.HasCompleteEnvironment(environment) || environment!.Target != report.Definition.Target
                    || environment.DataStateDeclaration != report.Definition.DataStateDeclaration)
                    throw new InvalidDataException("EXPERIMENT_ENVIRONMENT_INVALID");
            if (sample.Metrics is { } metrics && new double?[] { metrics.ClientElapsedMs, metrics.CpuMs, metrics.ServerElapsedMs, metrics.CompileCpuMs, metrics.CompileElapsedMs, metrics.LogicalReads }.Any(v => v.HasValue && (!double.IsFinite(v.Value) || v < 0)))
                throw new InvalidDataException("EXPERIMENT_METRIC_INVALID");
            if (sample.ActualPlan != null) { if (sample.Entry.Mode != ExperimentMode.ActualPlan) throw new InvalidDataException("EXPERIMENT_PLAN_MODE_INVALID"); ValidatePlan(sample.ActualPlan); }
            if (sample.Entry.Mode == ExperimentMode.ActualPlan && sample.Status == ExperimentSampleStatus.Completed && sample.ActualPlan == null) throw new InvalidDataException("EXPERIMENT_PLAN_MISSING");
        }
        if (report.Notices.Any(n => n == null || n.Length > 4096) || report.State == ExperimentState.Completed && (report.Notices.Length != 0 || report.Samples.Any(s => s.Status != ExperimentSampleStatus.Completed)))
            throw new InvalidDataException("EXPERIMENT_ARCHIVE_STATE_INVALID");
    }
    public static async Task SaveAsync(string path, ExperimentReport report, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        Validate(report);
        token.ThrowIfCancellationRequested();
        var payload = JsonSerializer.SerializeToElement(report);
        token.ThrowIfCancellationRequested();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new Envelope("SqlXmlAnalyzer.ExperimentArchive/1", ExperimentValidation.Hash(JsonSerializer.Serialize(payload)), payload));
        await WriteNewAsync(path, bytes, token).ConfigureAwait(false);
    }
    public static async Task<ExperimentReport> LoadAsync(string path, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("EXPERIMENT_ARCHIVE_BUDGET");
        using var buffer = new MemoryStream(); var chunk = new byte[8192]; int count;
        while ((count = await stream.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        { if (buffer.Length + count > MaximumBytes) throw new InvalidDataException("EXPERIMENT_ARCHIVE_BUDGET"); await buffer.WriteAsync(chunk.AsMemory(0, count), token).ConfigureAwait(false); }
        try
        {
            token.ThrowIfCancellationRequested();
            var envelope = JsonSerializer.Deserialize<Envelope>(buffer.ToArray()) ?? throw new InvalidDataException("EXPERIMENT_ARCHIVE_EMPTY");
            if (envelope.Format != "SqlXmlAnalyzer.ExperimentArchive/1" || envelope.Payload.ValueKind != JsonValueKind.Object
                || envelope.Sha256 != ExperimentValidation.Hash(JsonSerializer.Serialize(envelope.Payload))) throw new InvalidDataException("EXPERIMENT_ARCHIVE_HASH_INVALID");
            if (!envelope.Payload.TryGetProperty("Samples", out var samples) || samples.ValueKind != JsonValueKind.Array || samples.GetArrayLength() > ExperimentValidation.MaximumSamples)
                throw new InvalidDataException("EXPERIMENT_ARCHIVE_SHAPE_INVALID");
            var report = envelope.Payload.Deserialize<ExperimentReport>() ?? throw new InvalidDataException("EXPERIMENT_ARCHIVE_EMPTY");
            token.ThrowIfCancellationRequested();
            Validate(report);
            token.ThrowIfCancellationRequested();
            return report;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException or NullReferenceException)
        { throw new InvalidDataException("EXPERIMENT_ARCHIVE_INVALID", ex); }
    }
    internal static async Task WriteNewAsync(string path, byte[] bytes, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (bytes.Length > MaximumBytes) throw new InvalidDataException("EXPERIMENT_ARCHIVE_BUDGET");
        string fullPath = Path.GetFullPath(path), temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        bool created = false;
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
            { created = true; await stream.WriteAsync(bytes, token).ConfigureAwait(false); await stream.FlushAsync(token).ConfigureAwait(false); }
            token.ThrowIfCancellationRequested(); File.Move(temporary, fullPath, false);
        }
        finally { if (created && File.Exists(temporary)) File.Delete(temporary); }
    }
    // Share output is a deliberately separate, allowlisted summary, not an executable/importable archive.
    // No SQL, parameter values, target identifiers, user notes, plans, raw messages or catalog attachments are emitted.
    public static string CreateSharePreview(ExperimentReport report)
    {
        Validate(report);
        return JsonSerializer.Serialize(new
        {
            Format = "SqlXmlAnalyzer.ExperimentSummary/1", State = report.State.ToString(),
            Limits = new { report.Definition.Warmups, report.Definition.Repetitions, report.Definition.CommandTimeoutSeconds, report.Definition.TotalTimeoutSeconds },
            Excluded = new[] { "SQL", "Parameters", "Target", "Credentials", "Notes", "Messages", "ActualPlans", "CatalogAttachments" },
            SemanticEquivalence = "Not established by performance measurement",
            Samples = report.Samples.Select(s => new { s.Entry, Status = s.Status.ToString(), s.Rows, s.Bytes, s.FullyConsumed, s.CleanupConfirmed, s.Metrics }),
            Comparisons = ExperimentStatistics.Compare(report)
        }, new JsonSerializerOptions { WriteIndented = true });
    }
    public static Task SaveReviewedSummaryAsync(string path, ExperimentReport report, string reviewedPreview, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        string current = CreateSharePreview(report);
        if (!string.Equals(current, reviewedPreview, StringComparison.Ordinal)) throw new InvalidDataException("EXPERIMENT_EXPORT_PREVIEW_CHANGED");
        return WriteNewAsync(path, Encoding.UTF8.GetBytes(current), token);
    }
}
