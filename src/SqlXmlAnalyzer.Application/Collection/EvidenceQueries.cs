namespace SqlXmlAnalyzer.Application.Collection;

// Only these built-in statements can reach the driver. Identifiers are never interpolated.
public enum EvidenceQuery { Identity, DatabaseGuid, QueryStoreState, LastPlanState, QueryIds, History, HistoryWithReplica, Plans, Object, Columns, Indexes, Statistics, Histogram, RecentPlans }
public static class EvidenceQueries
{
    public static string Get(EvidenceQuery query) => query switch
    {
        EvidenceQuery.Identity => """
            SELECT CONVERT(nvarchar(128), SERVERPROPERTY('ServerName')) AS server_name,
              DB_NAME() AS database_name, DB_ID() AS database_id,
              CONVERT(nvarchar(128), SERVERPROPERTY('ProductVersion')) AS engine_version,
              CONVERT(int, SERVERPROPERTY('ProductMajorVersion')) AS major_version,
              CONVERT(int, SERVERPROPERTY('EngineEdition')) AS engine_edition,
              compatibility_level, CONVERT(nvarchar(36), replica_id) AS replica_id,
              HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DEFINITION') AS view_definition,
              HAS_PERMS_BY_NAME(DB_NAME(), 'DATABASE', 'VIEW DATABASE STATE') AS view_database_state
            FROM sys.databases WHERE database_id = DB_ID()
            """,
        EvidenceQuery.DatabaseGuid => "SELECT CONVERT(nvarchar(36), database_guid) AS database_guid FROM sys.database_recovery_status WHERE database_id = DB_ID()",
        EvidenceQuery.QueryStoreState => """
            SELECT actual_state_desc, COL_LENGTH('sys.query_store_runtime_stats', 'replica_group_id') AS replica_column
            FROM sys.database_query_store_options
            """,
        EvidenceQuery.LastPlanState => "SELECT CONVERT(int, value) AS enabled FROM sys.database_scoped_configurations WHERE name = 'LAST_QUERY_PLAN_STATS'",
        EvidenceQuery.QueryIds => """
            SELECT TOP (@take) q.query_id
            FROM sys.query_store_query q
            WHERE q.query_id > @after AND EXISTS
              (SELECT 1 FROM sys.query_store_plan p JOIN sys.query_store_runtime_stats r ON r.plan_id = p.plan_id
               JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
               WHERE p.query_id = q.query_id AND i.start_time < @to AND i.end_time > @from)
            ORDER BY q.query_id
            """,
        EvidenceQuery.History => History("CAST(NULL AS bigint)"),
        EvidenceQuery.HistoryWithReplica => History("r.replica_group_id"),
        EvidenceQuery.Plans => """
            SELECT p.query_id, p.plan_id, p.query_plan, t.query_sql_text
            FROM sys.query_store_plan p JOIN sys.query_store_query q ON q.query_id = p.query_id
            JOIN sys.query_store_query_text t ON t.query_text_id = q.query_text_id
            WHERE p.query_id = @query ORDER BY p.plan_id
            """,
        EvidenceQuery.Object => """
            SELECT t.object_id, s.name AS schema_name, t.name AS table_name,
              HAS_PERMS_BY_NAME(QUOTENAME(s.name) + '.' + QUOTENAME(t.name), 'OBJECT', 'VIEW DEFINITION') AS view_definition
            FROM sys.tables t JOIN sys.schemas s ON s.schema_id = t.schema_id
            WHERE s.name = @schema AND t.name = @table
            """,
        EvidenceQuery.Columns => """
            SELECT c.column_id, c.name, SCHEMA_NAME(t.schema_id) AS type_schema, t.name AS type_name,
              c.max_length, c.precision, c.scale, c.is_nullable, c.collation_name
            FROM sys.columns c JOIN sys.types t ON t.user_type_id = c.user_type_id
            WHERE c.object_id = @object ORDER BY c.column_id
            """,
        EvidenceQuery.Indexes => """
            SELECT i.index_id, i.name, i.type_desc, i.is_unique, i.is_primary_key, i.is_unique_constraint,
              i.has_filter, i.filter_definition, i.is_disabled, i.is_hypothetical,
              ic.index_column_id, ic.key_ordinal, ic.is_descending_key, ic.is_included_column,
              c.column_id, c.name AS column_name
            FROM sys.indexes i LEFT JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
            LEFT JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
            WHERE i.object_id = @object ORDER BY i.index_id, ic.index_column_id
            """,
        EvidenceQuery.Statistics => """
            SELECT s.stats_id, s.name, s.auto_created, s.user_created, s.no_recompute, s.has_filter, s.filter_definition,
              sc.stats_column_id, c.column_id, c.name AS column_name, p.last_updated, p.rows, p.rows_sampled,
              p.steps, p.unfiltered_rows, p.modification_counter
            FROM sys.stats s JOIN sys.stats_columns sc ON sc.object_id = s.object_id AND sc.stats_id = s.stats_id
            JOIN sys.columns c ON c.object_id = sc.object_id AND c.column_id = sc.column_id
            OUTER APPLY sys.dm_db_stats_properties(s.object_id, s.stats_id) p
            WHERE s.object_id = @object ORDER BY s.stats_id, sc.stats_column_id
            """,
        EvidenceQuery.Histogram => """
            SELECT s.stats_id, h.step_number,
              CASE CONVERT(nvarchar(128), SQL_VARIANT_PROPERTY(h.range_high_key, 'BaseType'))
                WHEN 'char' THEN CONVERT(nvarchar(max), CONVERT(varchar(8000), h.range_high_key))
                WHEN 'varchar' THEN CONVERT(nvarchar(max), CONVERT(varchar(8000), h.range_high_key))
                WHEN 'binary' THEN CONVERT(nvarchar(max), CONVERT(varchar(max), CONVERT(varbinary(8000), h.range_high_key), 1))
                WHEN 'varbinary' THEN CONVERT(nvarchar(max), CONVERT(varchar(max), CONVERT(varbinary(8000), h.range_high_key), 1))
                WHEN 'float' THEN CONVERT(nvarchar(max), CONVERT(float, h.range_high_key), 3)
                WHEN 'real' THEN CONVERT(nvarchar(max), CONVERT(real, h.range_high_key), 3)
                WHEN 'money' THEN CONVERT(nvarchar(max), CONVERT(money, h.range_high_key), 2)
                WHEN 'smallmoney' THEN CONVERT(nvarchar(max), CONVERT(smallmoney, h.range_high_key), 2)
                ELSE CONVERT(nvarchar(max), h.range_high_key, 126)
              END AS range_high_key,
              CONVERT(nvarchar(128), SQL_VARIANT_PROPERTY(h.range_high_key, 'BaseType')) AS boundary_type,
              h.range_rows, h.equal_rows, h.distinct_range_rows, h.average_range_rows
            FROM sys.stats s CROSS APPLY sys.dm_db_stats_histogram(s.object_id, s.stats_id) h
            WHERE s.object_id = @object ORDER BY s.stats_id, h.step_number
            """,
        EvidenceQuery.RecentPlans => """
            SELECT TOP (21) CONVERT(varchar(130), cp.plan_handle, 1) AS plan_handle, CONVERT(nvarchar(max), p.query_plan) AS query_plan
            FROM sys.dm_exec_cached_plans cp
            CROSS APPLY sys.dm_exec_plan_attributes(cp.plan_handle) a
            OUTER APPLY sys.dm_exec_query_plan_stats(cp.plan_handle) p
            WHERE a.attribute = 'dbid' AND CONVERT(int, a.value) = DB_ID() AND p.query_plan IS NOT NULL
            ORDER BY cp.plan_handle
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(query))
    };

    private static string History(string replica) => """
        SELECT q.query_id, p.plan_id, q.context_settings_id, CONVERT(varchar(18), q.query_hash, 1) AS query_hash,
          r.runtime_stats_interval_id, r.execution_type,
        """ + replica + """
           AS replica_group_id, i.start_time, i.end_time, r.count_executions,
          r.avg_duration, r.avg_cpu_time, r.avg_logical_io_reads
        FROM sys.query_store_plan p JOIN sys.query_store_query q ON q.query_id = p.query_id
        JOIN sys.query_store_runtime_stats r ON r.plan_id = p.plan_id
        JOIN sys.query_store_runtime_stats_interval i ON i.runtime_stats_interval_id = r.runtime_stats_interval_id
        WHERE p.query_id = @query AND i.start_time < @to AND i.end_time > @from
        ORDER BY p.plan_id, r.runtime_stats_interval_id, r.execution_type
        """;
}
