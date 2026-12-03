using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Tests;

public sealed class G5ReleaseHardeningTests
{
    [Theory]
    [InlineData("pending")]
    [InlineData("completed")]
    public async Task Project_ExcludesGeneratedEvidenceFromCompilation(string phase)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "SqlXmlAnalyzer.sln"))) root = root.Parent;
        root.Should().NotBeNull();
        string runs = Path.GetFullPath(Path.Combine(root!.FullName, "DOCS/verification/enhancement/G5/runs"));
        string directory = Path.GetFullPath(Path.Combine(runs, "test-" + Guid.NewGuid().ToString("N")));
        Path.GetDirectoryName(directory).Should().Be(runs);
        string generated = Path.Combine(directory, phase, "evidence", "hook", "Generated.cs");
        Directory.CreateDirectory(Path.GetDirectoryName(generated)!);
        File.WriteAllText(generated, "#error GENERATED_EVIDENCE_MUST_NOT_COMPILE");
        try
        {
            var start = new ProcessStartInfo("dotnet")
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
                RedirectStandardError = true, WorkingDirectory = root.FullName
            };
            foreach (string argument in new[] { "msbuild", "SqlXmlAnalyzer.csproj", "-getItem:Compile", "-nologo" })
                start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr).WaitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException("Project item evaluation timed out.");
            }
            process.ExitCode.Should().Be(0, await stderr);
            using var json = JsonDocument.Parse(await stdout);
            string[] items = json.RootElement.GetProperty("Items").GetProperty("Compile").EnumerateArray()
                .Select(item => item.GetProperty("Identity").GetString()!.Replace('\\', '/')).ToArray();
            items.Should().Contain("App.xaml.cs");
            items.Should().NotContain(item => item.StartsWith("DOCS/verification/enhancement/G5/runs/", StringComparison.OrdinalIgnoreCase));
        }
        finally { Directory.Delete(directory, recursive: true); }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("source-changed")]
    [InlineData("build-changed")]
    [InlineData("snapshot-changed")]
    [InlineData("snapshot-missing")]
    [InlineData("stage-write-failure")]
    [InlineData("completed-exists")]
    [InlineData("child-changed")]
    [InlineData("child-missing")]
    [InlineData("child-different-build")]
    [InlineData("original-removed-after-import")]
    [InlineData("completed-result-changed")]
    public async Task Evidence_FinalCommitRequiresUnchangedBuildAndBoundChildResults(string scenario)
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root != null && !File.Exists(Path.Combine(root.FullName, "SqlXmlAnalyzer.sln"))) root = root.Parent;
        root.Should().NotBeNull();
        string output = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-G5-" + Guid.NewGuid().ToString("N"));
        var start = new ProcessStartInfo("pwsh")
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true,
            RedirectStandardError = true, WorkingDirectory = root!.FullName
        };
        foreach (string argument in new[] { "-NoProfile", "-File", Path.Combine(root.FullName, "DOCS/verification/enhancement/G5/Test-G5Evidence.ps1"), "-Case", scenario, "-OutputDirectory", output })
            start.ArgumentList.Add(argument);
        try
        {
            using var process = Process.Start(start)!;
            Task<string> stdout = process.StandardOutput.ReadToEndAsync();
            Task<string> stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            try { await Task.WhenAll(process.WaitForExitAsync(timeout.Token), stdout, stderr).WaitAsync(timeout.Token); }
            catch (OperationCanceledException)
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
                throw new TimeoutException("G5 evidence regression timed out: " + scenario);
            }
            string detail = await stdout + Environment.NewLine + await stderr;
            process.ExitCode.Should().Be(0, detail);
            detail.Should().Contain("PASS: " + scenario);
        }
        finally { if (Directory.Exists(output)) Directory.Delete(output, recursive: true); }
    }

    [Theory]
    [InlineData("unknown", 1, true)]
    [InlineData("io", 1, false)]
    [InlineData("cancel", 130, false)]
    public void CompatibilityHook_ClassifiesWrappedFailuresAndPersistsDiagnostics(string kind, int expectedCode, bool dumpExpected)
    {
        string directory = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-G5-hook-" + Guid.NewGuid().ToString("N"));
        Exception cause = kind switch
        {
            "io" => new IOException("G5 expected failure"),
            "cancel" => new OperationCanceledException("G5 cancellation"),
            _ => new InvalidOperationException("G5 unexpected regression")
        };
        try
        {
            StartupHook.Run(() => throw new TargetInvocationException(cause), directory).Should().Be(expectedCode);
            string log = File.ReadAllText(Path.Combine(directory, "release.log"));
            if (kind != "cancel") log.Should().Contain("[ERROR]");
#if DEBUG
            log.Should().Contain("[DEBUG]");
#else
            log.Should().NotContain("[DEBUG]").And.NotContain("[WARN]").And.NotContain("[INFO]");
#endif
            string dumps = Path.Combine(directory, "dumps");
            if (dumpExpected)
            {
                string dump = Directory.GetFiles(dumps, "*.dmp", SearchOption.AllDirectories).Should().ContainSingle().Subject;
                MinidumpValidator.Validate(dump);
                Directory.GetFiles(dumps, "*.json", SearchOption.AllDirectories).Should().NotBeEmpty();
            }
            else Directory.Exists(dumps).Should().BeFalse();
        }
        finally { Logger.Shutdown(); if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true); }
    }
}
