using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using SqlXmlAnalyzer.Core.Models;

namespace SqlXmlAnalyzer.Core.Services;

/// <summary>Conservative literal normalization, never SQL expression execution or locale-dependent conversion.</summary>
internal static class ParameterValueNormalizer
{
    private static readonly Regex TypePattern = new("^([a-z]+)(?:\\(\\s*(max|[0-9]+)\\s*(?:,\\s*([0-9]+)\\s*)?\\))?$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex DecimalPattern = new("^[+-]?(?:[0-9]+(?:\\.[0-9]*)?|\\.[0-9]+)$",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    public static ParameterValue Read(string? dataType, string? raw)
    {
        if (raw == null) return new(ParameterValueState.Missing, null, null, null);
        string value = raw.Trim();
        for (int i = 0; i < 16 && value.StartsWith('(') && value.EndsWith(')'); i++) value = value[1..^1].Trim();
        if (value.Equals("NULL", StringComparison.OrdinalIgnoreCase)) return new(ParameterValueState.Null, raw, null, null);
        if (value.Length == 0) return new(ParameterValueState.Invalid, raw, null, null);
        if (string.IsNullOrWhiteSpace(dataType)) return Unknown();
        var match = TypePattern.Match(dataType.Trim().ToLowerInvariant());
        if (!match.Success) return Unknown();
        string type = match.Groups[1].Value;
        string argument = match.Groups[2].Value;
        string scaleArgument = match.Groups[3].Value;
        bool hasArgument = argument.Length > 0;
        if (type is "tinyint" or "smallint" or "int" or "bigint" or "bit")
        {
            if (hasArgument || value.Length > 128 || !BigInteger.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var number)) return Invalid(type);
            (BigInteger minimum, BigInteger maximum) = type switch
            {
                "tinyint" => (0, 255), "smallint" => (short.MinValue, short.MaxValue), "int" => (int.MinValue, int.MaxValue),
                "bit" => (0, 1), _ => (long.MinValue, long.MaxValue)
            };
            return number < minimum || number > maximum ? Invalid(type) : Available(number.ToString(CultureInfo.InvariantCulture), type);
        }
        if (type is "decimal" or "numeric" or "dec")
        {
            int precision = 18, scale = 0;
            if (hasArgument && (!int.TryParse(argument, out precision) || precision is < 1 or > 38)
                || scaleArgument.Length > 0 && (!int.TryParse(scaleArgument, out scale) || scale < 0 || scale > precision)) return Invalid(type);
            if (value.Length > 128 || !DecimalPattern.IsMatch(value)) return Invalid(type);
            bool negative = value.StartsWith('-');
            string unsigned = value.TrimStart('+', '-');
            string[] parts = unsigned.Split('.');
            string integral = parts[0].TrimStart('0');
            string fraction = parts.Length == 2 ? parts[1].TrimEnd('0') : "";
            // Reject a representation requiring rounding; never silently turn it into another value.
            if (integral.Length > precision - scale || fraction.Length > scale) return Invalid(type);
            string normalized = (integral.Length == 0 ? "0" : integral) + (fraction.Length == 0 ? "" : "." + fraction);
            return Available(negative && normalized != "0" ? "-" + normalized : normalized, "decimal");
        }
        if (type is "real" or "float")
        {
            int precision = 53;
            if (scaleArgument.Length > 0 || type == "real" && hasArgument
                || hasArgument && (!int.TryParse(argument, out precision) || precision is < 1 or > 53)) return Invalid(type);
            bool single = type == "real" || precision <= 24;
            if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double number) || !double.IsFinite(number)) return Invalid(type);
            if (single) number = (float)number;
            if (!double.IsFinite(number) || number == 0 && value.Split(['e', 'E'], 2)[0].Any(c => c is >= '1' and <= '9')) return Invalid(type);
            return Available(number == 0 ? "0" : single ? ((float)number).ToString("R", CultureInfo.InvariantCulture) : number.ToString("R", CultureInfo.InvariantCulture), single ? "real" : "float");
        }
        if (type is "char" or "varchar" or "nchar" or "nvarchar")
        {
            if (scaleArgument.Length > 0 || !TrySqlString(value, out string decoded)) return Invalid(type);
            int length = 1;
            if (hasArgument && argument != "max" && (!int.TryParse(argument, out length) || length <= 0
                || length > (type.StartsWith('n') ? 4000 : 8000))) return Invalid(type);
            if (argument == "max" && type is "char" or "nchar") return Invalid(type);
            if (argument != "max" && decoded.Length > length) return Invalid(type);
            return Available(decoded, "string");
        }
        if (type is "binary" or "varbinary")
        {
            int length = 1;
            if (scaleArgument.Length > 0 || hasArgument && argument != "max" && (!int.TryParse(argument, out length) || length is < 1 or > 8000)
                || type == "binary" && argument == "max" || !value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)
                || value.Length % 2 != 0 || value.AsSpan(2).ContainsAnyExcept("0123456789abcdefABCDEF")
                || argument != "max" && (value.Length - 2) / 2 > length) return Invalid(type);
            return Available(value[2..].ToUpperInvariant(), "binary");
        }
        if (type == "uniqueidentifier")
        {
            if (hasArgument || !TrySqlString(value, out string decoded) || !Guid.TryParseExact(decoded, "D", out var guid)) return Invalid(type);
            return Available(guid.ToString("D"), type);
        }
        if (type == "date")
        {
            if (hasArgument || !TrySqlString(value, out string decoded)) return Invalid(type);
            // Other SQL date spellings depend on LANGUAGE/DATEFORMAT, which this input does not establish.
            if (!DateOnly.TryParseExact(decoded, ["yyyy-MM-dd", "yyyyMMdd"], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)) return Unknown();
            return Available(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), type);
        }
        return Unknown();

        ParameterValue Unknown() => new(ParameterValueState.Available, raw, null, null);
        ParameterValue Invalid(string family) => new(ParameterValueState.Invalid, raw, null, family);
        ParameterValue Available(string canonical, string family) => new(ParameterValueState.Available, raw, canonical, family);
    }

    public static ParameterComparison Compare(ParameterValue compiled, ParameterValue runtime)
    {
        if (compiled.State is ParameterValueState.Missing or ParameterValueState.Invalid || runtime.State is ParameterValueState.Missing or ParameterValueState.Invalid)
            return ParameterComparison.Unknown;
        if (compiled.State == ParameterValueState.Null && runtime.State == ParameterValueState.Null) return ParameterComparison.Equal;
        if (compiled.State == ParameterValueState.Null) return runtime.CanonicalValue == null ? ParameterComparison.Unknown : ParameterComparison.Different;
        if (runtime.State == ParameterValueState.Null) return compiled.CanonicalValue == null ? ParameterComparison.Unknown : ParameterComparison.Different;
        if (compiled.CanonicalValue == null || runtime.CanonicalValue == null || compiled.TypeFamily != runtime.TypeFamily) return ParameterComparison.Unknown;
        return StringComparer.Ordinal.Equals(compiled.CanonicalValue, runtime.CanonicalValue) ? ParameterComparison.Equal : ParameterComparison.Different;
    }

    private static bool TrySqlString(string value, out string decoded)
    {
        if (value.StartsWith("N'", StringComparison.OrdinalIgnoreCase)) value = value[1..];
        decoded = "";
        if (value.Length < 2 || value[0] != '\'' || value[^1] != '\'') return false;
        var text = new StringBuilder(value.Length - 2);
        for (int i = 1; i < value.Length - 1; i++)
        {
            char c = value[i];
            if (c == '\'' && (++i >= value.Length - 1 || value[i] != '\'')) return false;
            text.Append(c);
        }
        decoded = text.ToString();
        return true;
    }
}
