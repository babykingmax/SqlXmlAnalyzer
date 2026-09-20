namespace SqlXmlAnalyzer.Core.Configuration;

/// <summary>Allows a separate process to isolate persisted state without changing analysis or UI behavior.</summary>
public static class ApplicationDataPaths
{
    public const string RootVariable = "SQLXMLANALYZER_DATA_ROOT";

    public static string Root => Resolve(Environment.GetEnvironmentVariable(RootVariable));

    public static string Resolve(string? configuredRoot)
    {
        if (string.IsNullOrWhiteSpace(configuredRoot))
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SqlXmlAnalyzer");
        if (!Path.IsPathFullyQualified(configuredRoot))
            throw new ArgumentException($"{RootVariable} must be an absolute path.");
        return Path.GetFullPath(configuredRoot);
    }
}
