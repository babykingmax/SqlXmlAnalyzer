using System.Text.RegularExpressions;

namespace SqlXmlAnalyzer.Application.Services;

public static class InputFileCollector
{
    private static readonly string[] DefaultExclusions = [".git", "bin", "obj", ".vs", "publish-*", "backups", ".tmp.*"];

    public static IReadOnlyList<string> Collect(string rootPath, IEnumerable<string> extensions,
        IEnumerable<string>? additionalExclusions = null, CancellationToken cancellationToken = default) =>
        Collect(rootPath, extensions, additionalExclusions, cancellationToken,
            Directory.EnumerateFiles, Directory.EnumerateDirectories, File.GetAttributes);

    internal static IReadOnlyList<string> Collect(string rootPath, IEnumerable<string> extensions,
        IEnumerable<string>? additionalExclusions, CancellationToken cancellationToken,
        Func<string, IEnumerable<string>> enumerateFiles, Func<string, IEnumerable<string>> enumerateDirectories,
        Func<string, FileAttributes> getAttributes)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // Exists() collapses permission/I/O errors into false. Probe explicitly so a
        // missing or unreadable root cannot masquerade as a successful empty scan.
        if ((getAttributes(rootPath) & FileAttributes.Directory) == 0)
            throw new IOException("INPUT_COLLECTION_INVALID_ROOT: 扫描根路径不是目录。");
        Logger.Event(LogLevel.Debug, "INPUT_COLLECTION_STARTED", "开始收集扫描文件。");
        var allowed = extensions.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var exclusions = DefaultExclusions.Concat(additionalExclusions ?? [])
            .Select(pattern => pattern.Trim()).Where(pattern => pattern.Length != 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(pattern => new Regex("\\A" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "\\z",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))).ToArray();
        var files = new List<string>();
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(rootPath));
        while (pending.TryPop(out string? directory))
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                foreach (string file in enumerateFiles(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (allowed.Contains(Path.GetExtension(file))) files.Add(file);
                }
                foreach (string child in enumerateDirectories(directory))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (exclusions.Any(pattern => pattern.IsMatch(Path.GetFileName(child)))) continue;
                    // Junctions and symbolic links can point back to ancestors or outside the requested tree.
                    if ((getAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                    pending.Push(child);
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                // Never publish the partial list. The CLI exception boundary logs an
                // expected storage error and returns failure without requesting a dump.
                throw new IOException("INPUT_COLLECTION_INCOMPLETE: 无法完整枚举扫描目录；扫描已失败，请检查访问权限及存储状态。", exception);
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        files.Sort(StringComparer.OrdinalIgnoreCase);
        Logger.Event(LogLevel.Debug, "INPUT_COLLECTION_COMPLETED", $"文件收集完成；数量={files.Count}。");
        return files;
    }
}
