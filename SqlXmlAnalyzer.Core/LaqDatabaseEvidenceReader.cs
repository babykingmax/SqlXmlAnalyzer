using System.Text.Json;

namespace SqlXmlAnalyzer.Core;

/// <summary>Reads a bounded, explicit snapshot exported from sys.databases and optional locking_stats evidence.</summary>
public static class LaqDatabaseEvidenceReader
{
    public const int MaxBytes = 64 * 1024;

    public static IReadOnlyList<LaqDatabaseEvidence> ReadFile(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var stream = File.OpenRead(path);
        if (stream.Length > MaxBytes) throw new InvalidDataException("LAQ 数据库证据文件超过 64 KiB。");
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[4096];
        int count;
        while ((count = stream.Read(chunk, 0, Math.Min(chunk.Length, MaxBytes + 1 - (int)buffer.Length))) > 0)
        {
            buffer.Write(chunk, 0, count);
            if (buffer.Length > MaxBytes) throw new InvalidDataException("LAQ 数据库证据文件超过 64 KiB。");
        }
        return Parse(buffer.ToArray());
    }

    public static IReadOnlyList<LaqDatabaseEvidence> Parse(ReadOnlyMemory<byte> json)
    {
        if (json.Length > MaxBytes) throw new InvalidDataException("LAQ 数据库证据超过 64 KiB。");
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("LAQ 数据库证据应为 JSON 数组。");
        var result = new List<LaqDatabaseEvidence>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement row in document.RootElement.EnumerateArray())
        {
            if (result.Count >= 256 || row.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("LAQ 数据库证据行数或格式无效。");
            if (!row.TryGetProperty("database_id", out JsonElement idElement)
                || !int.TryParse(idElement.ToString(), out int id) || id <= 0 || !ids.Add(id.ToString()))
                throw new InvalidDataException("LAQ 数据库证据的 database_id 缺失、重复或无效。");
            bool? adr = Flag(row, "is_accelerated_database_recovery_on");
            bool? optimized = Flag(row, "is_optimized_locking_on");
            bool? rcsi = Flag(row, "is_read_committed_snapshot_on");
            bool? component = Flag(row, "laq_component_enabled");
            if (adr == null && optimized == null && rcsi == null && component == null)
                throw new InvalidDataException("LAQ 数据库证据没有可用的配置字段。");
            string? databaseName = null;
            if (row.TryGetProperty("name", out JsonElement name) && name.ValueKind != JsonValueKind.Null)
            {
                databaseName = name.ValueKind == JsonValueKind.String ? name.GetString() : null;
                if (string.IsNullOrWhiteSpace(databaseName) || databaseName.Length > 128)
                    throw new InvalidDataException("LAQ 数据库证据的 name 无效。");
            }
            DateTimeOffset? observedAt = null;
            if (row.TryGetProperty("observed_at", out JsonElement time) && time.ValueKind != JsonValueKind.Null)
            {
                string? stamp = time.ValueKind == JsonValueKind.String ? time.GetString() : null;
                int separator = stamp?.IndexOf('T') ?? -1;
                bool hasZone = stamp != null && (stamp.EndsWith('Z')
                    || separator >= 0 && (stamp.LastIndexOf('+') > separator || stamp.LastIndexOf('-') > separator));
                if (!hasZone || !DateTimeOffset.TryParse(stamp, out var parsed))
                    throw new InvalidDataException("LAQ 数据库证据的 observed_at 无效。");
                observedAt = parsed;
            }
            result.Add(new(id.ToString(), adr, optimized, rcsi, component, observedAt, databaseName));
        }
        if (result.Count == 0) throw new InvalidDataException("LAQ 数据库证据为空。");
        return Array.AsReadOnly(result.ToArray());
    }

    private static bool? Flag(JsonElement row, string name)
    {
        if (!row.TryGetProperty(name, out JsonElement value) || value.ValueKind == JsonValueKind.Null) return null;
        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number when value.TryGetInt32(out int number) && number is 0 or 1 => number == 1,
            _ => throw new InvalidDataException($"LAQ 数据库证据字段 {name} 应为 0、1 或布尔值。")
        };
    }
}
