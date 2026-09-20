namespace SqlXmlAnalyzer.Core.Configuration;

/// <summary>Process-start switches for independently retiring online entry points.</summary>
public sealed record EnhancementAvailability(bool CollectionEnabled, bool ExperimentsEnabled)
{
    public const string CollectionVariable = "SQLXMLANALYZER_DISABLE_COLLECTION";
    public const string ExperimentsVariable = "SQLXMLANALYZER_DISABLE_EXPERIMENTS";
    public static EnhancementAvailability Current { get; } = Read(Environment.GetEnvironmentVariable);

    public static EnhancementAvailability Read(Func<string, string?> read) =>
        new(Enabled(read(CollectionVariable)), Enabled(read(ExperimentsVariable)));

    // Unknown nonempty values disable: a misspelled switch must not enable database activity.
    private static bool Enabled(string? value) => string.IsNullOrWhiteSpace(value)
        || value.Trim() == "0" || value.Trim().Equals("false", StringComparison.OrdinalIgnoreCase);
}
