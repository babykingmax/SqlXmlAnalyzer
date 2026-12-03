using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace SqlXmlAnalyzer.Application.Collection;

public static class EvidenceArchive
{
    public const long MaximumBytes = 64 * 1024 * 1024;
    private sealed record Envelope(string Format, string Sha256, JsonElement Payload);

    public static async Task SaveAsync(string path, EvidenceCapture capture, CancellationToken token = default)
    {
        Validate(capture, token);
        byte[] bytes = Encode(capture);
        if (bytes.LongLength > Math.Min(MaximumBytes, capture.Request.MaxBytes)) throw new InvalidDataException("采集包超过字节预算，请缩小采集范围。");
        string fullPath = Path.GetFullPath(path);
        string temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".partial";
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 8192, true))
            {
                await stream.WriteAsync(bytes, token).ConfigureAwait(false);
                await stream.FlushAsync(token).ConfigureAwait(false);
            }
            token.ThrowIfCancellationRequested();
            File.Move(temporary, fullPath, false);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    internal static byte[] Encode(EvidenceCapture capture)
    {
        var payload = JsonSerializer.SerializeToElement(capture);
        string hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(payload)));
        return JsonSerializer.SerializeToUtf8Bytes(new Envelope("SqlXmlAnalyzer.Evidence/1", hash, payload));
    }

    internal static EvidenceCapture FitBudget(EvidenceCapture capture)
    {
        long limit = Math.Min(MaximumBytes, capture.Request.MaxBytes);
        if (limit < 16384 || Encode(capture).LongLength <= limit) return capture;
        Logger.Event(LogLevel.Error, "BUDGET_EXCEEDED", "采集包序列化达到预算，保留部分证据。");
        capture = capture with
        {
            Status = capture.Status == CaptureStatus.Canceled ? CaptureStatus.Canceled : CaptureStatus.Partial,
            Notices = capture.Notices.Append("BUDGET_EXCEEDED：包含清单后的包达到字节预算；部分证据已截断。").ToArray(),
            Capabilities = capture.Capabilities.Append(new EvidenceCapability("Package", EvidenceAvailability.Missing, "采集包达到字节预算。" )).ToArray()
        };
        // Geometric reduction bounds the serialization work even for many tiny records.
        while (Encode(capture).LongLength > limit)
        {
            if (capture.Plans.Count > 0) capture = capture with { Plans = capture.Plans.Take(capture.Plans.Count / 2).ToArray() };
            else if (capture.Catalog is { } catalog)
            {
                capture = capture with { Catalog = catalog.Histogram.Count > 0
                    ? catalog with { CompleteVisibility = false, Histogram = catalog.Histogram.Take(catalog.Histogram.Count / 2).ToArray() }
                    : null };
            }
            else if (capture.History.Count > 0) capture = capture with { History = capture.History.Take(capture.History.Count / 2).ToArray() };
            else break;
        }
        return capture;
    }

    public static async Task<EvidenceCapture> LoadAsync(string path, CancellationToken token = default)
    {
        await using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 8192, true);
        if (input.Length > MaximumBytes) throw new InvalidDataException("采集包超过 64 MiB。");
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int read;
        while ((read = await input.ReadAsync(chunk, token).ConfigureAwait(false)) != 0)
        {
            if (buffer.Length + read > MaximumBytes) throw new InvalidDataException("采集包超过 64 MiB。");
            await buffer.WriteAsync(chunk.AsMemory(0, read), token).ConfigureAwait(false);
        }
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(buffer.ToArray()) ?? throw new InvalidDataException("采集包为空。");
            if (envelope.Format != "SqlXmlAnalyzer.Evidence/1" || envelope.Payload.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("不支持的采集包格式。");
            var hash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(envelope.Payload)));
            if (!string.Equals(hash, envelope.Sha256, StringComparison.Ordinal)) throw new InvalidDataException("采集包完整性校验失败。");
            ValidateCollectionSizes(envelope.Payload);
            EvidenceCatalogContract.ValidateJson(envelope.Payload, token);
            var capture = envelope.Payload.Deserialize<EvidenceCapture>() ?? throw new InvalidDataException("缺少采集记录。");
            Validate(capture, token);
            return capture;
        }
        catch (JsonException) { throw new InvalidDataException("采集包 JSON 无效。"); }
    }

    private static void ValidateCollectionSizes(JsonElement payload)
    {
        foreach (var (name, maximum) in new[] { ("History", 100000), ("Plans", 100000), ("Capabilities", 100), ("Notices", 1000) })
            if (!payload.TryGetProperty(name, out var array) || array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > maximum)
                throw new InvalidDataException("采集包记录数量或结构无效。");
    }

    public static void Validate(EvidenceCapture capture, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (capture.FormatVersion != 1 || capture.Request == null || capture.Capabilities == null || capture.History == null
            || capture.Plans == null || capture.Notices == null || !Enum.IsDefined(capture.Status)
            || capture.Plans.Count > 100000 || capture.History.Count > 100000 || capture.Capabilities.Count > 100
            || capture.Notices.Count > 1000 || capture.FinishedUtc < capture.StartedUtc)
            throw new InvalidDataException("采集包记录或版本无效。");
        capture.Request.Validate();
        if (capture.Capabilities.Any(c => c == null || !Enum.IsDefined(c.Availability)) || capture.Notices.Any(n => n == null))
            throw new InvalidDataException("采集包能力或说明无效。");
        EvidenceCatalogContract.Validate(capture.Catalog, capture.Request.MaxRows, token);
        foreach (var bucket in capture.History)
        {
            token.ThrowIfCancellationRequested();
            if (bucket == null || bucket.Executions < 0 || bucket.EndUtc <= bucket.StartUtc || bucket.MeanDurationUs < 0
                || bucket.TotalCpuUs < 0 || bucket.TotalLogicalReadsPages < 0) throw new InvalidDataException("历史指标无效。");
        }
        if (capture.History.Select(h => h.Key).Distinct().Count() != capture.History.Count
            || capture.Plans.Any(p => p == null) || capture.Plans.Select(p => p.Key).Distinct().Count() != capture.Plans.Count)
            throw new InvalidDataException("采集包存在重复或空记录。");
        foreach (var plan in capture.Plans)
        {
            token.ThrowIfCancellationRequested();
            if (plan.Xml == null || plan.Source is not ("QueryStoreCompiledPlan" or "LastActualPlanCache")) throw new InvalidDataException("计划来源无效。");
            var document = SafeXmlHelper.ParseSafe(plan.Xml, new SqlXmlAnalyzer.Core.Services.DocumentReadOptions(), token);
            if (document.Root?.Name != System.Xml.Linq.XName.Get("ShowPlanXML", "http://schemas.microsoft.com/sqlserver/2004/07/showplan"))
                throw new InvalidDataException("采集计划不是 ShowPlanXML。");
        }
    }
}
