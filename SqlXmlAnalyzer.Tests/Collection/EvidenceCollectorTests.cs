using FluentAssertions;
using Microsoft.Data.SqlClient;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Tests.Collection;

public class EvidenceCollectorTests
{
    internal static CollectionRequest Request => new(DateTimeOffset.Parse("2026-09-19T00:00:00Z"), DateTimeOffset.Parse("2026-09-19T01:00:00Z"));
    internal static EvidenceConnection Connection => new() { Server = "host", Database = "db" };
    internal sealed class FakeSession : IEvidenceSession, IEvidenceSessionFactory
    {
        public readonly List<EvidenceQuery> Calls = [];
        public bool Disposed;
        public int Major = 16;
        public bool Enabled;
        public Func<EvidenceQuery, IReadOnlyDictionary<string, object>, IReadOnlyList<EvidenceRow>?>? Handler;
        public Task<IEvidenceSession> OpenAsync(EvidenceConnection connection, CancellationToken token) => Task.FromResult<IEvidenceSession>(this);
        public Task<IReadOnlyList<EvidenceRow>> ReadAsync(EvidenceQuery query, IReadOnlyDictionary<string, object> parameters,
            EvidenceBudget budget, int timeoutSeconds, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); Calls.Add(query);
            var rows = Handler?.Invoke(query, parameters) ?? (query switch
            {
                EvidenceQuery.Identity => [EvidenceRow.From(("server_name", "actual-host"), ("database_name", "actual-db"), ("database_id", 7),
                    ("engine_version", Major + ".0.1.0"), ("major_version", Major), ("engine_edition", 3), ("compatibility_level", 160), ("view_definition", 1))],
                EvidenceQuery.DatabaseGuid => [EvidenceRow.From(("database_guid", "bbbc1e4a-b8f0-4328-83c0-1a234ab81031"))],
                EvidenceQuery.QueryStoreState => [EvidenceRow.From(("actual_state_desc", Enabled ? "READ_WRITE" : "OFF"), ("replica_column", null))],
                EvidenceQuery.LastPlanState => [EvidenceRow.From(("enabled", Enabled ? 1 : 0))],
                _ => Array.Empty<EvidenceRow>()
            });
            foreach (var row in rows) budget.Consume(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(row).Length);
            return Task.FromResult(rows);
        }
        public ValueTask DisposeAsync() { Disposed = true; return ValueTask.CompletedTask; }
    }
    internal sealed class Reporter : IUnexpectedErrorReporter
    {
        public int Calls;
        public UnexpectedErrorReport Report(Exception exception, string operation) { Calls++; return new(null, null, "test dump unavailable"); }
    }

    [Theory] [InlineData(15)] [InlineData(16)] [InlineData(17)]
    public async Task Collect_SupportedVersionsDistinguishDisabledCapabilities(int major)
    {
        var fake = new FakeSession { Major = major };
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request, default);
        result.Database!.Server.Should().Be("actual-host");
        result.Capabilities.Should().Contain(c => c.Feature == "QueryStore" && c.Availability == EvidenceAvailability.NotEnabled);
        result.Status.Should().Be(CaptureStatus.Partial);
        fake.Disposed.Should().BeTrue();
        fake.Calls.Should().NotContain(EvidenceQuery.QueryIds).And.NotContain(EvidenceQuery.RecentPlans);
    }
    [Fact] public async Task Collect_UnsupportedVersionDoesNotIssueNewerTemplates()
    {
        var fake = new FakeSession { Major = 14 };
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request, default);
        result.Capabilities.Should().Contain(c => c.Availability == EvidenceAvailability.Unsupported);
        fake.Calls.Should().NotContain(EvidenceQuery.QueryStoreState);
    }
    [Fact] public async Task Collect_PermissionDeniedDoesNotBlockOtherEvidence()
    {
        var fake = new FakeSession { Handler = (q, _) => q == EvidenceQuery.QueryStoreState ? throw new UnauthorizedAccessException("private data") : null };
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request, default);
        result.Capabilities.Should().Contain(c => c.Feature == "QueryStore" && c.Availability == EvidenceAvailability.PermissionDenied);
        fake.Calls.Should().Contain(EvidenceQuery.LastPlanState);
        string.Join(" ", result.Notices).Should().NotContain("private data");
    }
    [Fact] public async Task Collect_HistoryRowsAreAggregatedAndEmptyCacheIsMissing()
    {
        var fake = new FakeSession { Enabled = true, Handler = (q, _) => q switch
        {
            EvidenceQuery.QueryIds => [EvidenceRow.From(("query_id", 10L))],
            EvidenceQuery.History => [QueryHistoryAggregationTests.Row(2, 1000), QueryHistoryAggregationTests.Row(8, 6000)],
            _ => null
        }};
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request, default);
        result.History.Single().MeanDurationMs.Should().Be(5);
        result.Capabilities.Should().Contain(c => c.Feature == "RecentPlans" && c.Availability == EvidenceAvailability.Missing);
    }
    [Fact] public async Task Collect_QueryLimitIsPartialAndKeysetPagingDoesNotRepeatQueries()
    {
        var afters = new List<long>();
        var fake = new FakeSession { Enabled = true, Handler = (q, p) =>
        {
            if (q != EvidenceQuery.QueryIds) return null;
            long after = (long)p["@after"]; afters.Add(after);
            return Enumerable.Range(1, (int)p["@take"]).Select(i => EvidenceRow.From(("query_id", after + i))).ToArray();
        }};
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request with { MaxQueries = 25, RecentPlans = false }, default);
        afters.Should().Equal(0, 20);
        fake.Calls.Count(q => q == EvidenceQuery.History).Should().Be(25);
        result.Status.Should().Be(CaptureStatus.Partial);
    }
    [Fact] public async Task Collect_ReplicaColumnSelectsOnlyCompatibleTemplate()
    {
        var fake = new FakeSession { Enabled = true, Handler = (q, _) => q switch
        {
            EvidenceQuery.QueryStoreState => [EvidenceRow.From(("actual_state_desc", "READ_ONLY"), ("replica_column", 8))],
            EvidenceQuery.QueryIds => [EvidenceRow.From(("query_id", 10L))],
            _ => null
        }};
        await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request, default);
        fake.Calls.Should().Contain(EvidenceQuery.HistoryWithReplica).And.NotContain(EvidenceQuery.History);
    }
    [Theory] [InlineData("timeout")] [InlineData("budget")] [InlineData("cancel")]
    public async Task Collect_ExpectedFailuresReleaseConnectionWithoutDump(string kind)
    {
        var reporter = new Reporter();
        var fake = new FakeSession { Handler = (q, _) => q == EvidenceQuery.QueryStoreState ? throw kind switch
        { "timeout" => new TimeoutException(), "budget" => new OperationBudgetExceededException(), _ => new OperationCanceledException() } : null };
        var result = await new SqlServerEvidenceCollector(fake, reporter).CollectAsync(Connection, Request, default);
        result.Status.Should().Be(CaptureStatus.Partial);
        fake.Disposed.Should().BeTrue(); reporter.Calls.Should().Be(0);
    }
    [Fact] public async Task Collect_UnknownFailureCapturesDumpAndKeepsIdentity()
    {
        var reporter = new Reporter();
        var fake = new FakeSession { Handler = (q, _) => q == EvidenceQuery.QueryStoreState ? throw new InvalidOperationException("bug") : null };
        var result = await new SqlServerEvidenceCollector(fake, reporter).CollectAsync(Connection, Request, default);
        result.Database.Should().NotBeNull(); result.Status.Should().Be(CaptureStatus.Partial);
        reporter.Calls.Should().Be(1); fake.Disposed.Should().BeTrue();
    }
    [Fact] public async Task Collect_PreCanceledDoesNotConnect()
    {
        var fake = new FakeSession();
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request, new CancellationToken(true));
        result.Status.Should().Be(CaptureStatus.Canceled); fake.Calls.Should().BeEmpty();
    }
    [Fact] public async Task Collect_RowBudgetRetainsIdentityAsPartial()
    {
        var fake = new FakeSession();
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request with { MaxRows = 1 }, default);
        result.Status.Should().Be(CaptureStatus.Partial); result.Database.Should().NotBeNull();
        result.Notices.Should().Contain(s => s.Contains("BUDGET_EXCEEDED")); fake.Disposed.Should().BeTrue();
    }
    [Fact] public async Task Collect_InvalidWindowDoesNotConnect()
    {
        var fake = new FakeSession();
        var result = await new SqlServerEvidenceCollector(fake).CollectAsync(Connection, Request with { ToUtc = Request.FromUtc.AddDays(2) }, default);
        result.Status.Should().Be(CaptureStatus.Failed); fake.Calls.Should().BeEmpty();
    }
    [Fact] public void Connection_UsesEncryptedValidatedNonPooledCredentialSafeBuilder()
    {
        var connection = new EvidenceConnection { Server = "host;Encrypt=false", Database = "db", IntegratedSecurity = false, UserName = "user", Password = "secret" };
        var builder = new SqlConnectionStringBuilder(SqlEvidenceSessionFactory.BuildConnectionString(connection));
        builder.DataSource.Should().Be("host;Encrypt=false"); builder.Encrypt.Should().Be(SqlConnectionEncryptOption.Mandatory);
        builder.TrustServerCertificate.Should().BeFalse(); builder.Pooling.Should().BeFalse(); builder.PersistSecurityInfo.Should().BeFalse();
        System.Text.Json.JsonSerializer.Serialize(connection).Should().NotContain("secret"); connection.ToString().Should().NotContain("secret");
    }
    [Fact] public void Templates_AreSelectOnlyAndObjectIdentityIsParameterized()
    {
        foreach (var query in Enum.GetValues<EvidenceQuery>())
        {
            var text = EvidenceQueries.Get(query);
            text.TrimStart().Should().StartWith("SELECT");
            System.Text.RegularExpressions.Regex.IsMatch(text, @"\b(INSERT|UPDATE|DELETE|ALTER|CREATE|DROP|EXEC|DBCC|INTO)\b", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Should().BeFalse();
        }
        EvidenceQueries.Get(EvidenceQuery.Object).Should().Contain("@schema").And.Contain("@table");
    }
}
