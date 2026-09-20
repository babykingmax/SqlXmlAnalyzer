using System.Text;
using System.Text.RegularExpressions;

namespace SqlXmlAnalyzer.Core.Diagnostics;

public static class SafeLogText
{
    public const int MaximumBytes = 16 * 1024;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(50);
    private static readonly Regex Payload = new(@"(?is)(\b(select|insert|update|delete|exec|execute|merge|create|alter|drop|truncate|declare)\b|<\?xml|<ShowPlanXML|<deadlock|\[XML\]|\b(server|data source|user id|integrated security)\s*=|@\w+\s*[:=])", RegexOptions.Compiled, Timeout);
    private static readonly Regex Secrets = new(@"(?i)\b(password|pwd|token|access_token|authorization|connectionstring|parameter(?:value)?|sql|xml)\s*[:=].*", RegexOptions.Compiled, Timeout);
    private static readonly Regex Paths = new(@"(?i)([a-z]:[\\/]|\\\\|/home/|/Users/)[^\r\n]*", RegexOptions.Compiled, Timeout);
    private static readonly Regex Quoted = new("'[^']*'|\"[^\"]*\"", RegexOptions.Compiled, Timeout);

    public static string Clean(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        // Bound regex input before inspecting untrusted text.
        bool truncated = value.Length > 8192;
        value = value[..Math.Min(value.Length, 8192)];
        try
        {
            if (Payload.IsMatch(value)) return "[payload redacted]";
            value = Secrets.Replace(value, "$1=[redacted]");
            value = Paths.Replace(value, "[path redacted]");
            value = Quoted.Replace(value, "[value redacted]");
            value = value.Replace('\r', ' ').Replace('\n', ' ').Replace('\t', ' ');
            return Bound(value, MaximumBytes - 2048, truncated);
        }
        catch (RegexMatchTimeoutException) { return "[payload redacted: inspection budget exceeded]"; }
    }

    public static string ExceptionSummary(Exception exception)
    {
        try { return exception.GetType().Name + ": " + Clean(exception.Message); }
        catch { return exception.GetType().Name + " (exception formatting failed)"; }
    }

    public static string Bound(string value, int bytes, bool truncated = false)
    {
        const string marker = " [truncated]";
        var builder = new StringBuilder();
        int used = 0;
        foreach (var rune in value.EnumerateRunes())
        {
            if (used + rune.Utf8SequenceLength > bytes - marker.Length) { truncated = true; break; }
            builder.Append(rune.ToString());
            used += rune.Utf8SequenceLength;
        }
        if (truncated) builder.Append(marker);
        return builder.ToString();
    }
}
