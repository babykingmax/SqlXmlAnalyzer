using System.Globalization;
using System.Text.Json;

namespace SqlXmlAnalyzer.Core.Configuration;

/// <summary>Product review thresholds, not SQL Server performance guarantees. Both conditions are required.</summary>
public sealed record WaitDiagnosticThresholds
{
    public const string CurrentVersion = "1.0";
    public static WaitDiagnosticThresholds Default { get; } = new();

    public WaitDiagnosticThresholds(string version = CurrentVersion, decimal warningTotalMilliseconds = 1000,
        decimal warningWaitCount = 10)
    {
        if (version != CurrentVersion || warningTotalMilliseconds <= 0 || warningWaitCount <= 0
            || decimal.Truncate(warningWaitCount) != warningWaitCount)
            throw new InvalidDataException("WAIT_THRESHOLDS_INVALID: 等待阈值必须使用版本 1.0、正毫秒数和正整数次数。");
        Version = version;
        WarningTotalMilliseconds = warningTotalMilliseconds;
        WarningWaitCount = warningWaitCount;
    }

    public string Version { get; }
    public decimal WarningTotalMilliseconds { get; }
    public decimal WarningWaitCount { get; }
    internal string FingerprintText => string.Join(":", Version,
        WarningTotalMilliseconds.ToString("G29", CultureInfo.InvariantCulture), WarningWaitCount.ToString("G29", CultureInfo.InvariantCulture));

    internal static WaitDiagnosticThresholds Parse(JsonElement root)
    {
        var members = root.EnumerateObject().Where(p => p.Name.Equals("WaitDiagnosticThresholds", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (members.Length == 0) return Default;
        if (members.Length != 1 || members[0].Value.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("WAIT_THRESHOLDS_INVALID: WaitDiagnosticThresholds 必须为唯一对象。");
        var values = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var property in members[0].Value.EnumerateObject())
            if (!values.TryAdd(property.Name, property.Value))
                throw new InvalidDataException("WAIT_THRESHOLDS_INVALID: 等待阈值属性重复。");
        string version = CurrentVersion;
        if (values.TryGetValue("Version", out var versionValue))
        {
            if (versionValue.ValueKind != JsonValueKind.String) throw new InvalidDataException("WAIT_THRESHOLDS_INVALID: Version 必须是字符串。");
            version = versionValue.GetString()!;
        }
        decimal Number(string name, decimal fallback)
        {
            if (!values.TryGetValue(name, out var value)) return fallback;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDecimal(out decimal number))
                throw new InvalidDataException("WAIT_THRESHOLDS_INVALID: 等待阈值必须是有效数值。");
            return number;
        }
        return new(version, Number("WarningTotalMilliseconds", Default.WarningTotalMilliseconds),
            Number("WarningWaitCount", Default.WarningWaitCount));
    }
}
