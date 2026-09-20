using System.Collections.ObjectModel;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Mvvm;

namespace SqlXmlAnalyzer.ViewModels;

public sealed class DatabaseEvidenceViewModel : ObservableObject
{
    private readonly ISqlServerEvidenceCollector _collector;
    public DatabaseEvidenceViewModel(ISqlServerEvidenceCollector? collector = null)
    {
        _collector = collector ?? new SqlServerEvidenceCollector();
        ToUtc = DateTimeOffset.UtcNow;
        FromUtc = ToUtc.AddHours(-24);
    }
    private CancellationTokenSource? _cancellation;
    private bool _busy;
    private string _status = "离线模式可导入采集包。在线采集仅运行内置只读查询。";
    private EvidenceCapture? _capture;
    private QueryHistoryBucket? _selectedHistory;
    private CapturedPlan? _selectedPlan;
    private readonly Guid _profileId = Guid.NewGuid();
    public string Server { get; set; } = "localhost";
    public string Database { get; set; } = "";
    public bool IntegratedSecurity { get; set; } = true;
    public bool TrustServerCertificate { get; set; }
    public string UserName { get; set; } = "";
    public string Schema { get; set; } = "dbo";
    public string Table { get; set; } = "";
    public bool CollectHistory { get; set; } = true;
    public bool CollectRecentPlans { get; set; } = true;
    public DateTimeOffset FromUtc { get; set; }
    public DateTimeOffset ToUtc { get; set; }
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); OnPropertyChanged(nameof(IsIdle)); } }
    public bool IsIdle => !IsBusy;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public EvidenceCapture? Capture => _capture;
    public string Provenance => _capture == null ? "尚无证据" : $"{_capture.Database?.Server} / {_capture.Database?.Database} (ID {_capture.Database?.DatabaseId}, GUID {_capture.Database?.DatabaseGuid ?? "不可见"})\n引擎 {_capture.Database?.EngineVersion}；兼容级别 {_capture.Database?.CompatibilityLevel}；采集 UTC {_capture.StartedUtc:u} ～ {_capture.FinishedUtc:u}；状态 {_capture.Status}";
    public string Notices => _capture == null ? "" : string.Join(Environment.NewLine, _capture.Notices);
    public string CatalogSummary => _capture?.Catalog is { } c ? $"{c.Schema}.{c.Table} / object_id={c.ObjectId}；采集 UTC {c.CollectedUtc:u}；目录完整性：{c.CompleteVisibility}。不据此建议删除索引。" : "未采集对象目录。填写 schema/table 后读取列、索引、统计与直方图。";
    public System.Data.DataView Columns { get; private set; } = new System.Data.DataTable().DefaultView;
    public System.Data.DataView Indexes { get; private set; } = new System.Data.DataTable().DefaultView;
    public System.Data.DataView Statistics { get; private set; } = new System.Data.DataTable().DefaultView;
    public System.Data.DataView Histogram { get; private set; } = new System.Data.DataTable().DefaultView;
    private static System.Data.DataView ToTable(IReadOnlyList<EvidenceRow>? rows, CatalogSection section)
    {
        var table = new System.Data.DataTable();
        if (rows == null) return table.DefaultView;
        foreach (var key in EvidenceCatalogContract.GetFields(section)) table.Columns.Add(key);
        foreach (var row in rows) table.Rows.Add(table.Columns.Cast<System.Data.DataColumn>().Select(c => (object?)row.Text(c.ColumnName) ?? DBNull.Value).ToArray());
        return table.DefaultView;
    }
    public ObservableCollection<EvidenceCapability> Capabilities { get; } = [];
    public ObservableCollection<QueryHistoryBucket> History { get; } = [];
    public ObservableCollection<CapturedPlan> Plans { get; } = [];
    public QueryHistoryBucket? SelectedHistory
    {
        get => _selectedHistory;
        set
        {
            if (SetProperty(ref _selectedHistory, value) && value != null)
                SelectedPlan = Plans.FirstOrDefault(p => p.QueryId == value.QueryId && p.PlanId == value.PlanId);
        }
    }
    public CapturedPlan? SelectedPlan { get => _selectedPlan; set => SetProperty(ref _selectedPlan, value); }

    public async Task CollectAsync(string password)
    {
        if (IsBusy) return;
        IsBusy = true;
        _cancellation = new();
        Status = "正在只读采集；连接 10 秒，单查询 30 秒，总计 120 秒，最多 100 个查询/10000 行/64 MiB。";
        try
        {
            var connection = new EvidenceConnection { ProfileId = _profileId, Server = Server, Database = Database, IntegratedSecurity = IntegratedSecurity,
                TrustServerCertificate = TrustServerCertificate, UserName = UserName, Password = password };
            var request = new CollectionRequest(FromUtc.ToUniversalTime(), ToUtc.ToUniversalTime())
            { History = CollectHistory, RecentPlans = CollectRecentPlans, Schema = string.IsNullOrWhiteSpace(Table) ? null : Schema, Table = string.IsNullOrWhiteSpace(Table) ? null : Table };
            // Also keeps parsing/aggregation off the dispatcher even for an immediately completed provider.
            var capture = await Task.Run(() => _collector.CollectAsync(connection, request, _cancellation.Token));
            Publish(capture);
        }
        catch (Exception ex) { Status = ExceptionPolicy.Describe(ex, "Collection.UI"); }
        finally { _cancellation.Dispose(); _cancellation = null; IsBusy = false; }
    }
    public void Cancel() => _cancellation?.Cancel();
    public void Publish(EvidenceCapture capture)
    {
        // Validate and prepare all bounded tables before replacing the currently displayed evidence.
        EvidenceCatalogContract.Validate(capture.Catalog, capture.Request.MaxRows);
        var columns = ToTable(capture.Catalog?.Columns, CatalogSection.Columns);
        var indexes = ToTable(capture.Catalog?.Indexes, CatalogSection.Indexes);
        var statistics = ToTable(capture.Catalog?.Statistics, CatalogSection.Statistics);
        var histogram = ToTable(capture.Catalog?.Histogram, CatalogSection.Histogram);
        Columns = columns; Indexes = indexes; Statistics = statistics; Histogram = histogram;
        _capture = capture;
        SelectedHistory = null; SelectedPlan = null;
        Capabilities.Clear(); foreach (var item in capture.Capabilities) Capabilities.Add(item);
        History.Clear(); foreach (var item in QueryHistoryAggregation.ReplaceSnapshot(capture)) History.Add(item);
        Plans.Clear(); foreach (var item in capture.Plans) Plans.Add(item);
        Status = $"{capture.Status}：历史 {History.Count} 个窗口，计划 {Plans.Count} 个。重复导入替换当前快照，不累加。";
        OnPropertyChanged(nameof(Capture)); OnPropertyChanged(nameof(Provenance)); OnPropertyChanged(nameof(Notices)); OnPropertyChanged(nameof(CatalogSummary));
        OnPropertyChanged(nameof(Columns)); OnPropertyChanged(nameof(Indexes)); OnPropertyChanged(nameof(Statistics)); OnPropertyChanged(nameof(Histogram));
    }
    public async Task ImportAsync(string path)
    {
        if (IsBusy) return;
        IsBusy = true;
        _cancellation = new();
        try
        {
            Publish(await Task.Run(() => EvidenceArchive.LoadAsync(path, _cancellation.Token)));
            Status += " 包内来源为文件声明；SHA-256 仅校验完整性，不验证来源真实性。";
        }
        catch (Exception ex) { Status = ExceptionPolicy.Describe(ex, "Collection.Import"); }
        finally { _cancellation.Dispose(); _cancellation = null; IsBusy = false; }
    }
    public async Task SaveAsync(string path)
    {
        if (IsBusy || _capture == null) return;
        IsBusy = true;
        _cancellation = new();
        try { await Task.Run(() => EvidenceArchive.SaveAsync(path, _capture, _cancellation.Token)); Status = "已保存本地原始证据包（包含 SQL/数据库标识，未脱敏，不含连接凭据）。"; }
        catch (Exception ex) { Status = ExceptionPolicy.Describe(ex, "Collection.Save"); }
        finally { _cancellation.Dispose(); _cancellation = null; IsBusy = false; }
    }
}
