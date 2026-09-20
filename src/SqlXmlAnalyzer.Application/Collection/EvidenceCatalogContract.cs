using System.Text.Json;

namespace SqlXmlAnalyzer.Application.Collection;

public enum CatalogSection { Columns, Indexes, Statistics, Histogram }

// The archive and UI share the fixed SQL projection. Never derive a table schema from imported keys.
public static class EvidenceCatalogContract
{
    public const int MaximumRows = 100000;
    public const long MaximumCells = 2000000;
    public const int MaximumTextLength = 1024 * 1024;
    private static readonly HashSet<string> TextFields = new("name type_schema type_name collation_name type_desc filter_definition column_name last_updated range_high_key boundary_type".Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> BooleanFields = new("is_nullable is_unique is_primary_key is_unique_constraint has_filter is_disabled is_hypothetical is_descending_key is_included_column auto_created user_created no_recompute".Split(' '), StringComparer.Ordinal);
    private static readonly HashSet<string> RealFields = new("range_rows equal_rows average_range_rows".Split(' '), StringComparer.Ordinal);
    private static readonly IReadOnlyList<string>[] Fields =
    [
        Array.AsReadOnly("column_id name type_schema type_name max_length precision scale is_nullable collation_name".Split(' ')),
        Array.AsReadOnly("index_id name type_desc is_unique is_primary_key is_unique_constraint has_filter filter_definition is_disabled is_hypothetical index_column_id key_ordinal is_descending_key is_included_column column_id column_name".Split(' ')),
        Array.AsReadOnly("stats_id name auto_created user_created no_recompute has_filter filter_definition stats_column_id column_id column_name last_updated rows rows_sampled steps unfiltered_rows modification_counter".Split(' ')),
        Array.AsReadOnly("stats_id step_number range_high_key boundary_type range_rows equal_rows distinct_range_rows average_range_rows".Split(' '))
    ];

    public static IReadOnlyList<string> GetFields(CatalogSection section) => Fields[(int)section];

    public static void Validate(CatalogSnapshot? catalog, int maxRows, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (catalog == null) return;
        IReadOnlyList<EvidenceRow>[] groups = [catalog.Columns, catalog.Indexes, catalog.Statistics, catalog.Histogram];
        long rows = 0, cells = 0;
        for (int i = 0; i < groups.Length; i++)
        {
            var group = groups[i] ?? throw Invalid();
            CheckBudget(ref rows, ref cells, group.Count, Fields[i].Count, maxRows);
            foreach (var row in group)
            {
                token.ThrowIfCancellationRequested();
                if (row?.Values == null || row.Values.Count > Fields[i].Count) throw Invalid();
                foreach (var (key, value) in row.Values) ValidateField(Fields[i], key, value);
            }
        }
    }

    // Reject oversized/foreign shapes before deserializing millions of dictionaries and values.
    internal static void ValidateJson(JsonElement payload, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!payload.TryGetProperty("Catalog", out var catalog) || catalog.ValueKind == JsonValueKind.Null) return;
        if (catalog.ValueKind != JsonValueKind.Object) throw Invalid();
        long rows = 0, cells = 0;
        foreach (var section in Enum.GetValues<CatalogSection>())
        {
            var fields = GetFields(section);
            if (!catalog.TryGetProperty(section.ToString(), out var group) || group.ValueKind != JsonValueKind.Array) throw Invalid();
            CheckBudget(ref rows, ref cells, group.GetArrayLength(), fields.Count, MaximumRows);
            foreach (var row in group.EnumerateArray())
            {
                token.ThrowIfCancellationRequested();
                if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("Values", out var values)
                    || values.ValueKind != JsonValueKind.Object) throw Invalid();
                var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var field in values.EnumerateObject())
                {
                    if (!names.Add(field.Name)) throw Invalid();
                    ValidateField(fields, field.Name, field.Value);
                }
            }
        }
    }

    private static void CheckBudget(ref long rows, ref long cells, int count, int width, int maxRows)
    {
        rows += count;
        cells += (long)count * width;
        if (rows > Math.Min(maxRows, MaximumRows) || cells > MaximumCells) throw Invalid();
    }

    private static void ValidateField(IReadOnlyList<string> fields, string key, JsonElement value)
    {
        if (!fields.Contains(key, StringComparer.Ordinal)
            || value.ValueKind is JsonValueKind.Object or JsonValueKind.Array or JsonValueKind.Undefined
            || value.ValueKind == JsonValueKind.String && value.GetString()!.Length > MaximumTextLength) throw Invalid();
        // Missing/null values are allowed for partial visibility and older version-1 packages.
        if (value.ValueKind == JsonValueKind.Null) return;
        if (TextFields.Contains(key))
        {
            if (value.ValueKind != JsonValueKind.String) throw Invalid();
        }
        else if (BooleanFields.Contains(key))
        {
            if (value.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
                && !(value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long bit) && bit is 0 or 1)) throw Invalid();
        }
        else if (value.ValueKind != JsonValueKind.Number || !RealFields.Contains(key) && !value.TryGetInt64(out _)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("目录字段、数据类型或展示预算无效。");
}
