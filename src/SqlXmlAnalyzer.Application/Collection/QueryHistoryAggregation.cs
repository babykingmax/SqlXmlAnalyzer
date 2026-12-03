namespace SqlXmlAnalyzer.Application.Collection;

public static class QueryHistoryAggregation
{
    public static IReadOnlyList<QueryHistoryBucket> Aggregate(IEnumerable<EvidenceRow> rows)
    {
        var result = new List<QueryHistoryBucket>();
        foreach (var group in rows.GroupBy(r => new
        {
            Query = r.Number("query_id"), Plan = r.Number("plan_id"), Context = r.Number("context_settings_id"),
            Hash = r.Text("query_hash"), Interval = r.Number("runtime_stats_interval_id"), Type = r.Number("execution_type"),
            Replica = r.Text("replica_group_id") == null ? (long?)null : r.Number("replica_group_id"),
            Start = r.Time("start_time"), End = r.Time("end_time")
        }))
        {
            long count = 0;
            decimal duration = 0, cpu = 0, reads = 0;
            foreach (var row in group)
            {
                long n = row.Number("count_executions");
                if (n < 0) throw new InvalidDataException("Query Store 次数无效。");
                if (n == 0) continue;
                decimal d = row.Decimal("avg_duration"), c = row.Decimal("avg_cpu_time"), r = row.Decimal("avg_logical_io_reads");
                if (d < 0 || c < 0 || r < 0) throw new InvalidDataException("Query Store 指标无效。");
                checked { count += n; duration += n * d; cpu += n * c; reads += n * r; }
            }
            var key = group.Key;
            result.Add(new(key.Query, key.Plan, key.Context, key.Hash, key.Interval, checked((int)key.Type), key.Replica,
                key.Start, key.End, count, count == 0 ? null : duration / count, count == 0 ? null : cpu, count == 0 ? null : reads));
        }
        return result;
    }

    // Replace whole snapshots, including removed buckets in an active interval. Never accumulate imports.
    public static IReadOnlyList<QueryHistoryBucket> ReplaceSnapshot(EvidenceCapture capture) =>
        capture.History.GroupBy(h => h.Key).Select(g => g.Last()).ToArray();
}
