using System.Text.Json;

namespace SqlXmlAnalyzer.Core.Diagnostics;

public sealed record InterruptedIncident(Guid IncidentId, bool DumpPresent, bool PartialPresent);

public static class IncidentRetention
{
    private static readonly HashSet<string> OwnedFiles = new(StringComparer.OrdinalIgnoreCase)
    { "run.json", "ready.json", "capture.json", "exception.json", "process.dmp", "process.dmp.partial", "exception.json.partial",
        "capture.json.partial", "snapshot.request", "snapshot.cancel", "snapshot.done", "stop", "completed.json", "completed.json.partial", "active.lease", "exception-events.txt", "candidate.dmp", "candidate.dmp.partial", "linked-incident.json", "linked-incident.json.partial" };

    public static IReadOnlyList<InterruptedIncident> FindInterrupted(string root)
    {
        var result = new List<InterruptedIncident>();
        foreach (var directory in OwnedDirectories(root))
        {
            if (File.Exists(Path.Combine(directory, "completed.json"))) continue;
            try
            {
                using var lease = new FileStream(Path.Combine(directory, "active.lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                Guid id = ReadLinkedIncidentId(directory) ?? Guid.ParseExact(Path.GetFileName(directory), "N");
                result.Add(new(id, File.Exists(Path.Combine(directory, "process.dmp")),
                    File.Exists(Path.Combine(directory, "process.dmp.partial"))));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        return result.GroupBy(i => i.IncidentId).Select(g => new InterruptedIncident(g.Key, g.Any(i => i.DumpPresent), g.Any(i => i.PartialPresent))).ToArray();
    }

    public static void Prune(string root) => Prune(root, null);

    internal static void PruneAfterCompletion(string directory)
    {
        try
        {
            // Count the completed incident after releasing its lease, while
            // preserving the diagnostic path just returned to the caller.
            string fullPath = Path.GetFullPath(directory);
            Prune(Path.GetDirectoryName(fullPath)!, fullPath);
        }
        catch (Exception)
        {
            try { EmergencyLog.Write("INCIDENT_RETENTION_FAILED"); } catch { }
        }
    }

    private static void Prune(string root, string? protectedDirectory)
    {
        var directories = OwnedDirectories(root).ToArray();
        var owned = new HashSet<string>(directories, StringComparer.OrdinalIgnoreCase);
        string? LinkedTarget(string directory)
        {
            if (ReadLinkedIncidentId(directory) is not { } id) return null;
            string target = Path.Combine(root, id.ToString("N"));
            return !string.Equals(target, directory, StringComparison.OrdinalIgnoreCase) && owned.Contains(target) ? target : null;
        }
        string? protectedLinkedDirectory = protectedDirectory == null ? null : LinkedTarget(protectedDirectory);
        var histories = new List<(string Path, long Bytes, bool Incident, DateTime Modified)>();
        foreach (string directory in directories)
        {
            try
            {
                // Active sessions do not consume the completed-incident count quota.
                using var lease = new FileStream(Path.Combine(directory, "active.lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                bool evidence = new[] { "exception.json", "exception.json.partial", "capture.json", "capture.json.partial",
                    "process.dmp", "process.dmp.partial", "candidate.dmp", "candidate.dmp.partial" }.Any(name => File.Exists(Path.Combine(directory, name)));
                // A link-only session is an alias of an existing owned incident,
                // not another crash. Its bytes still participate in the budget.
                bool linkedOnly = !evidence && LinkedTarget(directory) != null;
                bool incident = !linkedOnly && (!File.Exists(Path.Combine(directory, "completed.json")) || evidence);
                histories.Add((directory, new DirectoryInfo(directory).EnumerateFiles().Sum(f => f.Length), incident, File.GetLastWriteTimeUtc(Path.Combine(directory, "run.json"))));
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
        long total = histories.Sum(h => h.Bytes);
        int remaining = histories.Count(h => h.Incident);
        foreach (var history in histories.OrderBy(h => h.Modified))
        {
            string directory = history.Path;
            if (string.Equals(directory, protectedDirectory, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(directory, protectedLinkedDirectory, StringComparison.OrdinalIgnoreCase)) continue;
            if (history.Incident && remaining <= 5 && total <= 500L * 1024 * 1024 && history.Modified >= DateTime.UtcNow.AddDays(-14)) continue;
            try
            {
                LogStorage.EnsureNoLinks(directory);
                var entries = new DirectoryInfo(directory).EnumerateFileSystemInfos().ToArray();
                if (entries.Any(f => f is DirectoryInfo || !OwnedFiles.Contains(f.Name) || (f.Attributes & FileAttributes.ReparsePoint) != 0)) continue;
                long bytes = entries.Cast<FileInfo>().Sum(f => f.Length);
                // Keep both ownership and lease markers when any payload deletion fails.
                // Delete sharing permits our final unlink, but still excludes active readers/writers.
                using (var lease = new FileStream(Path.Combine(directory, "active.lease"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.Delete))
                {
                    foreach (var file in entries.Where(f => f.Name != "active.lease" && f.Name != "run.json")) File.Delete(file.FullName);
                    File.Delete(Path.Combine(directory, "active.lease"));
                    File.Delete(Path.Combine(directory, "run.json"));
                }
                Directory.Delete(directory, false);
                total -= bytes;
                if (history.Incident) remaining--;
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static Guid? ReadLinkedIncidentId(string directory)
    {
        try
        {
            string path = Path.Combine(directory, "linked-incident.json");
            LogStorage.EnsureNoLinks(path);
            // Hold a read-only sharing handle while checking and parsing so the
            // file cannot grow beyond the limit between those operations.
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > 4096) return null;
            using var json = JsonDocument.Parse(stream);
            return json.RootElement.TryGetProperty("IncidentId", out var value) && value.TryGetGuid(out var id) && id != Guid.Empty ? id : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    private static IEnumerable<string> OwnedDirectories(string root)
    {
        LogStorage.EnsureNoLinks(root);
        if (!Directory.Exists(root)) return [];
        return Directory.EnumerateDirectories(root, "*", SearchOption.TopDirectoryOnly).Where(directory =>
        {
            try
            {
                if (!Guid.TryParseExact(Path.GetFileName(directory), "N", out _) || (File.GetAttributes(directory) & FileAttributes.ReparsePoint) != 0) return false;
                string marker = Path.Combine(directory, "run.json");
                if (!File.Exists(marker) || new FileInfo(marker).Length > 4096) return false;
                LogStorage.EnsureNoLinks(marker);
                using var json = JsonDocument.Parse(File.ReadAllText(marker));
                return json.RootElement.GetProperty("Owner").GetString() == "SqlXmlAnalyzer" && json.RootElement.GetProperty("Protocol").GetInt32() == 1;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException or KeyNotFoundException or InvalidOperationException) { return false; }
        }).ToArray();
    }
}
