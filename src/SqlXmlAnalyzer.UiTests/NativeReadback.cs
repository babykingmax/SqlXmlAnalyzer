namespace SqlXmlAnalyzer.UiTests;

public static class NativeReadback
{
    public static void CancellationAvailable(bool actualEnabled)
    {
        if (!actualEnabled) throw new ProbeIssue("BLOCKED", "UNCONFIRMED", "CANCELLATION_NOT_OBSERVED; no pending operation and no cancel action inferred");
    }
    public static void CancellationCompleted(string actualStatus) => SemanticAssertions.Equal("已取消", actualStatus, "actual cancellation state");
    public static void FullCopy(string actual, string expected) => SemanticAssertions.Sql(actual, expected);

    public static DataObject? ClipboardSnapshot(IDataObject? source)
    {
        if (source == null) return null;
        string[] supported = [DataFormats.UnicodeText, DataFormats.Text, DataFormats.OemText, DataFormats.StringFormat,
            DataFormats.Rtf, DataFormats.Html, DataFormats.CommaSeparatedValue, DataFormats.FileDrop, DataFormats.Locale];
        string[] formats = source.GetFormats(autoConvert: false);
        // Do not deserialize arbitrary clipboard object formats or erase formats we cannot preserve.
        if (formats.Any(format => !supported.Contains(format, StringComparer.Ordinal)))
            throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "CLIPBOARD_FORMAT_CANNOT_BE_SAFELY_PRESERVED; no copy sent");
        var snapshot = new DataObject();
        foreach (string format in formats)
        {
            object? value = source.GetData(format, autoConvert: false);
            object? copy = value switch
            {
                string text => text, string[] files => files.ToArray(), int number => number,
                MemoryStream bytes => new MemoryStream(bytes.ToArray()), null => null,
                _ => throw new ProbeIssue("BLOCKED", "ENVIRONMENT", "CLIPBOARD_VALUE_CANNOT_BE_SAFELY_PRESERVED")
            };
            if (copy != null) snapshot.SetData(format, autoConvert: false, copy);
        }
        return snapshot;
    }
}
