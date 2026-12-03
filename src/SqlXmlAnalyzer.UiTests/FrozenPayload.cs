using System.Text.Json;

namespace SqlXmlAnalyzer.UiTests;

public sealed record PayloadFile(string Path, string SHA256, long Bytes);
public sealed record PayloadManifest(string Source, string Destination, bool Stable, PayloadFile[] Files);
public sealed record VerifiedPayload(string Directory, int FileCount, string ManifestSHA256, DateTimeOffset VerifiedUtc);
public sealed record VerifiedApplication(string AppBuildId, string AppPath, string AppSHA256, string CoreSHA256, VerifiedPayload Payload);

public static class FrozenPayload
{
    public static VerifiedPayload Verify(string directory)
    {
        directory = Path.GetFullPath(directory).TrimEnd(Path.DirectorySeparatorChar);
        string manifestPath = directory + ".manifest.json";
        if (!File.Exists(manifestPath)) throw new ProbeIssue("BLOCKED", "HARNESS_DEFECT", "Frozen payload manifest is required: " + manifestPath);
        var manifest = JsonSerializer.Deserialize<PayloadManifest>(File.ReadAllText(manifestPath), EvidenceBundle.Json)
            ?? throw new InvalidDataException("Empty payload manifest");
        if (!manifest.Stable || !directory.Equals(Path.GetFullPath(manifest.Destination), StringComparison.OrdinalIgnoreCase) || manifest.Files.Length == 0)
            throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Invalid frozen payload identity");
        var found = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
            .Select(p => Path.GetRelativePath(directory, p).Replace('\\', '/')).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        var expected = manifest.Files.Select(f => f.Path).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!found.SequenceEqual(expected, StringComparer.OrdinalIgnoreCase)) throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Frozen payload file list changed");
        foreach (var file in manifest.Files)
        {
            string path = Path.GetFullPath(Path.Combine(directory, file.Path));
            if (!path.StartsWith(directory + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Manifest path escapes payload");
            Validation.RequireHash(path, file.SHA256);
        }
        return new(directory, found.Length, EvidenceBundle.Hash(manifestPath), DateTimeOffset.UtcNow);
    }

    public static VerifiedApplication VerifyApplication(string appPath)
    {
        appPath = Path.GetFullPath(appPath);
        var directory = new DirectoryInfo(Path.GetDirectoryName(appPath)!);
        if (directory.Name != "app" || directory.Parent == null || Path.GetFileName(appPath) != "SqlXmlAnalyzer.exe")
            throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Expected frozen <BuildId>/app/SqlXmlAnalyzer.exe identity");
        var payload = Verify(directory.FullName);
        string corePath = Path.Combine(directory.FullName, "SqlXmlAnalyzer.Core.dll");
        if (!File.Exists(appPath) || !File.Exists(corePath))
            throw new ProbeIssue("FAIL", "HARNESS_DEFECT", "Frozen application executable/Core is missing");
        // The expected fixture's historical AppBuildId is provenance, not the current binary identity.
        return new(directory.Parent.Name, appPath, EvidenceBundle.Hash(appPath), EvidenceBundle.Hash(corePath), payload);
    }
}
