using System.Text;
using System.Text.RegularExpressions;

namespace SqlXmlAnalyzer.Core.Diagnostics;

public sealed record LogStorageOptions(long FileBytes = 10 * 1024 * 1024, long TotalBytes = 100 * 1024 * 1024, int RetentionDays = 7);

internal sealed class LogStorage : IDisposable
{
    private readonly LogStorageOptions _options;
    private readonly string _directory;
    private readonly bool _managed;
    private StreamWriter _writer;
    private long _bytes;
    public string Path { get; private set; }

    public LogStorage(string? customPath, LogStorageOptions options, string? managedDirectory = null)
    {
        if (options.FileBytes < 256 || options.TotalBytes < options.FileBytes || options.RetentionDays < 1)
            throw new ArgumentOutOfRangeException(nameof(options));
        _options = options;
        _managed = customPath == null;
        _directory = System.IO.Path.GetFullPath(customPath == null ? managedDirectory ?? Logger.GetDefaultLogDirectory() : System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(customPath))!);
        EnsureNoLinks(_directory);
        if (_managed) DiagnosticFileAccess.CreatePrivateDirectory(_directory);
        else Directory.CreateDirectory(_directory);
        Path = customPath == null ? NewPath() : System.IO.Path.GetFullPath(customPath);
        EnsureNoLinks(Path);
        _writer = Open(Path, customPath != null);
        _bytes = _writer.BaseStream.Length;
        try { if (_managed) Prune(_options.FileBytes); }
        catch { _writer.Dispose(); throw; }
    }

    private string NewPath() => System.IO.Path.Combine(_directory,
        $"SqlXmlAnalyzer_{DateTime.UtcNow:yyyyMMddTHHmmssfffZ}_{Environment.ProcessId}_{Guid.NewGuid():N}.log");

    private static StreamWriter Open(string path, bool append) => new(new FileStream(path,
        append ? FileMode.Append : FileMode.CreateNew, FileAccess.Write, FileShare.Read), new UTF8Encoding(false)) { AutoFlush = true };

    public void Write(string line)
    {
        int length = Encoding.UTF8.GetByteCount(line) + Encoding.UTF8.GetByteCount(Environment.NewLine);
        if (_bytes > 0 && _bytes + length > _options.FileBytes)
        {
            string next = NewPath();
            var replacement = Open(next, false);
            try { _writer.Dispose(); }
            catch { replacement.Dispose(); throw; }
            _writer = replacement;
            Path = next;
            _bytes = 0;
            if (_managed) Prune(Math.Max(length, _options.FileBytes));
        }
        _writer.WriteLine(line);
        _bytes += length;
    }

    public void Flush() => _writer.Flush();
    public void Dispose() => _writer.Dispose();

    internal static void EnsureNoLinks(string path)
    {
        for (string? current = System.IO.Path.GetFullPath(path); current != null; current = System.IO.Path.GetDirectoryName(current))
            if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Diagnostic paths cannot traverse reparse points.");
    }

    private void Prune(long pendingBytes)
    {
        // Reserve the active file's capacity at rotation, without scanning the
        // directory for every log message. Open files always remain protected.
        EnsureNoLinks(_directory);
        var owned = new DirectoryInfo(_directory).EnumerateFiles("SqlXmlAnalyzer_*.log", SearchOption.TopDirectoryOnly)
            .Where(f => Regex.IsMatch(f.Name, @"^SqlXmlAnalyzer_\d{8}T\d{9}Z_\d+_[0-9a-f]{32}\.log$"))
            .Where(f => (f.Attributes & FileAttributes.ReparsePoint) == 0).OrderBy(f => f.LastWriteTimeUtc).ToArray();
        long total = owned.Sum(f => f.Length) + pendingBytes;
        foreach (var file in owned)
        {
            if (file.FullName == Path || (file.LastWriteTimeUtc >= DateTime.UtcNow.AddDays(-_options.RetentionDays) && total <= _options.TotalBytes)) continue;
            try
            {
                // Delete through the exclusive handle: a concurrently active file cannot be removed.
                using var handle = new FileStream(file.FullName, FileMode.Open, FileAccess.ReadWrite, FileShare.None, 1, FileOptions.DeleteOnClose);
                total -= handle.Length;
            }
            catch (IOException) { /* Active files remain owned by their writers. */ }
            catch (UnauthorizedAccessException) { /* Retention is best effort; never broaden permissions. */ }
        }
    }
}
