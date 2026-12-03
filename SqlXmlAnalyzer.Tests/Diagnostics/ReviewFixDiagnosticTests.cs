using System.IO;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Refactoring;
using SqlXmlAnalyzer.Refactoring.Rules;
using SqlXmlAnalyzer.Application.Services;

namespace SqlXmlAnalyzer.Tests.Diagnostics;

public sealed class ReviewFixDiagnosticTests : IDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "SqlXmlAnalyzer-review-fixes-" + Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RewriteFailure_PreservesSqlAndSeparatesStorageErrorsFromFatalIncidents(bool storageFailure)
    {
        Directory.CreateDirectory(_directory);
        Logger.Shutdown();
        string log = Path.Combine(_directory, "review.log");
        Logger.Initialize(customLogFilePath: log);
        using var factory = LoggerFactory.Create(builder => builder
            .SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace)
            .AddProvider(new ApplicationLoggerProvider()));
        const string sql = "SELECT a.Id FROM PrivateReviewA a WHERE a.Id IN (SELECT b.Id FROM PrivateReviewB b);";
        Exception failure = storageFailure ? new IOException("synthetic storage failure") : new InvalidOperationException("synthetic rule failure");
        var reporter = new UnexpectedErrorReporter(new WindowsMiniDumpWriter(), Path.Combine(_directory, "incidents"));
        var engine = new SqlRefactoringEngine([new SubqueryToJoinRule(), new FailingRule(failure)], new DefaultRuleFilter(),
            factory.CreateLogger<SqlRefactoringEngine>(), reporter);
        var result = engine.Run(sql, new AnalysisReport([]), new(), false);
        result.IsSuccess.Should().BeFalse();
        result.OutputSql.Should().Be(sql);
        result.Context.RefactorChanges.Should().BeEmpty();
        if (storageFailure)
        {
            result.Diagnostic.Should().BeNull();
            Directory.Exists(Path.Combine(_directory, "incidents")).Should().BeFalse();
        }
        else
        {
            var incident = result.Diagnostic!;
            incident.DumpCreated.Should().BeTrue(incident.Failure);
            MinidumpValidator.Validate(incident.DumpPath!);
            var fatal = ExceptionPolicy.Fatal(failure, "ReviewFix.FatalBoundary", reporter);
            fatal.IncidentId.Should().Be(incident.IncidentId);
            fatal.DumpPath.Should().Be(incident.DumpPath);
            using var metadata = JsonDocument.Parse(File.ReadAllText(fatal.MetadataPath!));
            metadata.RootElement.GetProperty("Terminating").GetBoolean().Should().BeTrue();
        }
        Logger.Shutdown();
        string text = File.ReadAllText(log);
        text.Should().NotContain("PrivateReviewA").And.NotContain("PrivateReviewB");
        text.Should().Contain("[ERROR]");
        if (storageFailure) text.Should().NotContain("[CRITICAL]");
        else text.Should().Contain("[CRITICAL]");
#if DEBUG
        text.Should().Contain("[WARN]").And.Contain("UNSAFE_REWRITE_SKIPPED");
#else
        text.Should().NotContain("[DEBUG]").And.NotContain("[WARN]").And.NotContain("[INFO]");
#endif
    }

    private sealed class FailingRule(Exception failure) : ISqlRefactorRule
    {
        public string RuleId => "TEST_REVIEW_FAILURE";
        public string Name => "Injected failure";
        public string Description => Name;
        public int Priority => 0;
        public bool CanApply(TSqlFragment fragment, RefactorContext context) => true;
        public RuleResult Apply(TSqlFragment fragment, RefactorContext context) => throw failure;
    }

    public void Dispose()
    {
        Logger.Shutdown();
        if (Directory.Exists(_directory)) Directory.Delete(_directory, true);
    }
}
