namespace SqlXmlAnalyzer.UiTests;

public sealed record DesktopObservation(int? WtsState, int WtsError, bool InputAccessible, int InputError,
    string? InputDesktop, string CurrentDesktop, string WindowStation, bool CursorSucceeded, int CursorError);
public sealed record DesktopCondition(string Code, object? Actual, int? Win32Error = null);

public static class DesktopPreflight
{
    public static DesktopCondition[] Failures(DesktopObservation value)
    {
        var failures = new List<DesktopCondition>();
        if (value.WtsState == null) failures.Add(new("SESSION_QUERY_UNAVAILABLE", null, value.WtsError));
        else if (value.WtsState != 0) failures.Add(new("SESSION_NOT_ACTIVE", value.WtsState));
        if (!value.InputAccessible) failures.Add(new(value.InputError == 5 ? "INPUT_DESKTOP_ACCESS_DENIED" : "INPUT_DESKTOP_UNAVAILABLE", false, value.InputError));
        bool names = !string.IsNullOrEmpty(value.InputDesktop) && !value.InputDesktop.StartsWith("ERROR:", StringComparison.Ordinal)
            && !value.CurrentDesktop.StartsWith("ERROR:", StringComparison.Ordinal) && !value.WindowStation.StartsWith("ERROR:", StringComparison.Ordinal);
        if (!names) failures.Add(new("DESKTOP_NAME_UNAVAILABLE", new { value.InputDesktop, value.CurrentDesktop, value.WindowStation }));
        else
        {
            if (value.InputDesktop != value.CurrentDesktop) failures.Add(new("DESKTOP_MISMATCH", new { value.InputDesktop, value.CurrentDesktop }));
            if (value.InputDesktop != "Default" || value.WindowStation != "WinSta0") failures.Add(new("DESKTOP_NOT_NORMAL_INTERACTIVE", new { value.InputDesktop, value.WindowStation }));
        }
        if (!value.CursorSucceeded) failures.Add(new(value.CursorError == 5 ? "CURSOR_ACCESS_DENIED" : "CURSOR_UNAVAILABLE", false, value.CursorError));
        return failures.ToArray();
    }
    public static void Require(DesktopObservation observation)
    {
        var failures = Failures(observation);
        if (failures.Length > 0) throw new ProbeIssue("BLOCKED", "ENVIRONMENT", System.Text.Json.JsonSerializer.Serialize(failures));
    }
}
