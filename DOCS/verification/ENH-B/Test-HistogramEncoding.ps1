param(
    [string]$Server = 'localhost',
    [ValidateSet('Debug','Release')][string]$Configuration = 'Debug',
    [switch]$TrustTestCertificate
)
$ErrorActionPreference = 'Stop'
$repository = (Resolve-Path "$PSScriptRoot/../../..").Path
$assemblyPath = Join-Path $repository "src/SqlXmlAnalyzer.Application/bin/$Configuration/net8.0/SqlXmlAnalyzer.Application.dll"
[void][Reflection.Assembly]::LoadFrom($assemblyPath)
$template = [SqlXmlAnalyzer.Application.Collection.EvidenceQueries]::Get([SqlXmlAnalyzer.Application.Collection.EvidenceQuery]::Histogram)
$projection = $template.Substring(0, $template.IndexOf('FROM sys.stats', [StringComparison]::Ordinal))
# Exercise the production SELECT projection against constants only; no DDL, DML or configuration changes.
$cases = @'
WITH cases AS (
    SELECT * FROM (VALUES
      (1, CONVERT(sql_variant, CONVERT(binary(4), 0x00FF8041)), CONVERT(nvarchar(max), N'0x00FF8041')),
      (2, CONVERT(sql_variant, CONVERT(varbinary(8000), REPLICATE('x', 8000))), N'0x' + REPLICATE(CONVERT(nvarchar(max), N'78'), 8000)),
      (3, CONVERT(sql_variant, CONVERT(float, '1.2345678901234567')), N'1.2345678901234567e+000'),
      (4, CONVERT(sql_variant, CONVERT(money, '123.4567')), N'123.4567'),
      (5, CONVERT(sql_variant, CONVERT(smallmoney, '-123.4567')), N'-123.4567'),
      (6, CONVERT(sql_variant, CONVERT(decimal(38,0), '12345678901234567890123456789012345678')), N'12345678901234567890123456789012345678'),
      (7, CONVERT(sql_variant, CONVERT(decimal(38,37), '0.1234567890123456789012345678901234567')), N'0.1234567890123456789012345678901234567'),
      (8, CONVERT(sql_variant, CONVERT(datetime2(7), '2026-09-20T01:02:03.1234567')), N'2026-09-20T01:02:03.1234567'),
      (9, CONVERT(sql_variant, CONVERT(datetimeoffset(7), '2026-09-20T01:02:03.1234567+05:45')), N'2026-09-20T01:02:03.1234567+05:45'),
      (10, CONVERT(sql_variant, CONVERT(date, '20260920')), N'2026-09-20'),
      (11, CONVERT(sql_variant, CONVERT(time(7), '01:02:03.1234567')), N'01:02:03.1234567'),
      (12, CONVERT(sql_variant, CONVERT(varchar(8000), REPLICATE('x', 8000))), REPLICATE(CONVERT(nvarchar(max), N'x'), 8000)),
      (13, CONVERT(sql_variant, CONVERT(nvarchar(4000), REPLICATE(N'界', 4000))), REPLICATE(CONVERT(nvarchar(max), N'界'), 4000)),
      (14, CONVERT(sql_variant, CONVERT(uniqueidentifier, '12345678-1234-1234-1234-123456789ABC')), N'12345678-1234-1234-1234-123456789ABC'),
      (15, CONVERT(sql_variant, NULL), CONVERT(nvarchar(max), NULL)),
      (16, CONVERT(sql_variant, CONVERT(real, 1.5)), N'1.5000000000000000e+000'),
      (17, CONVERT(sql_variant, CONVERT(bigint, '-9223372036854775808')), N'-9223372036854775808'),
      (18, CONVERT(sql_variant, CONVERT(nvarchar(10), N' x  ')), N' x  ')
    ) v(step_number, boundary, expected)
), encoded AS (
'@
$tail = @'
FROM cases v
CROSS APPLY (SELECT 1 AS stats_id) s
CROSS APPLY (SELECT v.step_number, v.boundary AS range_high_key, 0 AS range_rows,
    0 AS equal_rows, 0 AS distinct_range_rows, 0 AS average_range_rows) h
)
SELECT e.step_number, COALESCE(e.boundary_type, N'NULL') AS boundary_type,
    CASE WHEN (e.range_high_key IS NULL AND c.expected IS NULL)
      OR (e.range_high_key COLLATE Latin1_General_100_BIN2 = c.expected COLLATE Latin1_General_100_BIN2
          AND DATALENGTH(e.range_high_key) = DATALENGTH(c.expected)) THEN 'PASS' ELSE 'FAIL' END AS result
FROM encoded e JOIN cases c ON c.step_number = e.step_number ORDER BY e.step_number;
'@
$query = "SET NOCOUNT ON;`n" + $cases + "`n" + $projection + "`n" + $tail
$temporary = Join-Path ([IO.Path]::GetTempPath()) ('SqlXmlAnalyzer-Histogram-' + [guid]::NewGuid().ToString('N') + '.sql')
try {
    [IO.File]::WriteAllText($temporary, $query, [Text.Encoding]::Unicode)
    $options = @('-b', '-r', '1', '-S', $Server, '-E', '-d', 'master', '-l', '10', '-h', '-1', '-W', '-s', '|', '-i', $temporary)
    if ($TrustTestCertificate) { $options += '-C' }
    $results = @(& sqlcmd @options)
    if ($LASTEXITCODE -ne 0) { throw "Read-only SQL validation failed: $results" }
    $rows = @($results | Where-Object { $_.Trim() })
    $rows | ForEach-Object { Write-Output $_ }
    if ($rows.Count -ne 18 -or @($rows | Where-Object { $_ -notmatch '\|PASS\s*$' }).Count) { throw 'Histogram encoding regression' }
    Write-Output ('PASS: 18 constant-only cases; application SHA256=' + (Get-FileHash -LiteralPath $assemblyPath).Hash)
}
finally { if (Test-Path -LiteralPath $temporary) { Remove-Item -LiteralPath $temporary } }
