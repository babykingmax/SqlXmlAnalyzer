using System.Collections.Immutable;
using System.IO;
using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.Application.Experiments;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Mvvm;

namespace SqlXmlAnalyzer.ViewModels;

public sealed class ExperimentViewModel : ObservableObject
{
    private readonly IExperimentSessionFactory _factory;
    private readonly IPerformanceExperimentRunner _runner;
    private readonly ExperimentFileOperations _files;
    private readonly IUnexpectedErrorReporter? _reporter;
    private CancellationTokenSource? _cancellation;
    private bool _busy;
    private string _status = "先探测专用测试库并核对身份。运行默认预热 1 次、测量 7 次；实际计划独立采集。";
    private ExperimentTarget? _target;
    private ExperimentReport? _report;
    private ExperimentSample? _selected;
    private string _summary = "性能测量不证明语义等价。请单独使用语义验证器，并在此记录证据。";
    private EvidenceCapture? _beforeIndex, _afterIndex;
    public ExperimentViewModel(IExperimentSessionFactory? factory = null, IPerformanceExperimentRunner? runner = null)
        : this(factory, runner, new ExperimentFileOperations()) { }
    internal ExperimentViewModel(IExperimentSessionFactory? factory, IPerformanceExperimentRunner? runner,
        ExperimentFileOperations files, IUnexpectedErrorReporter? reporter = null)
    {
        _factory = factory ?? new SqlExperimentSessionFactory();
        _runner = runner ?? new PerformanceExperimentRunner(_factory);
        _files = files;
        _reporter = reporter;
    }
    public string Server { get; set; } = @"(localdb)\MSSQLLocalDB";
    public string Database { get; set; } = "SxaExperiment_Test";
    public string ExecutionUser { get; set; } = "sxa_experiment_reader";
    public bool IntegratedSecurity { get; set; } = true;
    public bool TrustServerCertificate { get; set; }
    public string UserName { get; set; } = "";
    public string SqlA { get; set; } = "SELECT 1 AS Value;";
    public string SqlB { get; set; } = "SELECT 1 AS Value;";
    public string ParameterJson { get; set; } = "[{\"Name\":\"default\",\"Values\":[]}]";
    public string DataStateDeclaration { get; set; } = "";
    public string SemanticEvidenceNote { get; set; } = "";
    public string IndexChangeNote { get; set; } = "";
    public bool TestTargetConfirmed { get; set; }
    public bool CandidatesReviewed { get; set; }
    public bool CaptureActualPlans { get; set; } = true;
    public bool IsBusy { get => _busy; private set { SetProperty(ref _busy, value); OnPropertyChanged(nameof(IsIdle)); } }
    public bool IsIdle => !IsBusy;
    public string Status { get => _status; private set => SetProperty(ref _status, value); }
    public string Summary { get => _summary; private set => SetProperty(ref _summary, value); }
    public string TargetDescription => _target == null ? "目标尚未探测" : $"{_target.Server} / {_target.Database} · ID {_target.DatabaseId} · GUID {_target.DatabaseGuid}\nSQL Server {_target.EngineVersion} · 兼容级别 {_target.CompatibilityLevel}";
    public string IndexEvidenceDescription => $"人工索引变更附件：之前 {(_beforeIndex == null ? "未导入" : _beforeIndex.StartedUtc.ToString("u"))} / 之后 {(_afterIndex == null ? "未导入" : _afterIndex.StartedUtc.ToString("u"))}；应用不会执行 DDL。";
    public ExperimentReport? Report => _report;
    public string ArchivedDefinition => _report == null ? "尚无实验档案。" : JsonSerializer.Serialize(_report.Definition,
        // Plain WPF text, never HTML: keep SQL operators and Unicode readable.
        new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            Converters = { new JsonStringEnumConverter() } });
    public string ReportDescription => _report == null ? "尚无实验记录" : $"实验 {_report.ExperimentId} · {_report.State}\n{_report.Definition.Target.Server} / {_report.Definition.Target.Database} · GUID {_report.Definition.Target.DatabaseGuid} · UTC {_report.StartedUtc:u}";
    public string SemanticEvidence => "性能测量不证明语义等价。独立证据（用户声明）：" + (_report?.Definition.SemanticEvidenceNote ?? "尚未记录");
    public ObservableCollection<ExperimentSample> Samples { get; } = [];
    public ExperimentSample? SelectedSample { get => _selected; set { SetProperty(ref _selected, value); OnPropertyChanged(nameof(SelectedDetail)); } }
    public string SelectedDetail => _selected == null ? "选择样本查看原始统计消息。" : $"状态 {_selected.Status}；错误 {_selected.ErrorCode ?? "无"}；结果完整 {_selected.FullyConsumed}；清理确认 {_selected.CleanupConfirmed}\n实际计划 {(_selected.ActualPlan == null ? "无" : "已单独采集")}；消息截断 {_selected.MessagesTruncated}\n" + string.Join(Environment.NewLine, _selected.Messages);
    private EvidenceConnection Connection(string password) => new() { Server = Server, Database = Database, IntegratedSecurity = IntegratedSecurity, TrustServerCertificate = TrustServerCertificate, UserName = UserName, Password = password };

    public async Task ProbeAsync(string password)
    {
        if (IsBusy) return;
        IsBusy = true; _target = null; TestTargetConfirmed = false; OnPropertyChanged(nameof(TestTargetConfirmed)); OnPropertyChanged(nameof(TargetDescription));
        using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(30)); _cancellation = cancellation;
        try
        {
            _target = await _factory.ProbeAsync(Connection(password), ExecutionUser, cancellation.Token);
            OnPropertyChanged(nameof(TargetDescription)); Status = "探测通过。核对目标后勾选确认，再执行实验。";
        }
        catch (Exception ex) { Status = ExceptionPolicy.IsExpected(ex) ? ExceptionPolicy.Describe(ex, "Experiment.Probe") : ExperimentErrors.Record(ex); }
        finally { _cancellation = null; IsBusy = false; }
    }
    public async Task RunAsync(string password)
    {
        if (IsBusy) return;
        IsBusy = true; using var cancellation = new CancellationTokenSource(); _cancellation = cancellation;
        try
        {
            if (_target == null) throw new InvalidDataException("请先探测测试目标。");
            if (ParameterJson.Length > 128 * 1024) throw new InvalidDataException("参数配置超过预算。");
            var options = new JsonSerializerOptions(); options.Converters.Add(new JsonStringEnumConverter());
            var parameters = JsonSerializer.Deserialize<ImmutableArray<ExperimentParameterSet>>(ParameterJson, options);
            if ((_beforeIndex == null) != (_afterIndex == null)) throw new InvalidDataException("人工索引证据必须同时提供前后采集包。");
            var definition = new ExperimentDefinition(_target, ExecutionUser, new("A", SqlA), new("B", SqlB), parameters)
            {
                TestTargetConfirmed = TestTargetConfirmed, CandidatesReviewed = CandidatesReviewed, DataStateDeclaration = DataStateDeclaration,
                SemanticEvidenceNote = SemanticEvidenceNote, CaptureActualPlans = CaptureActualPlans,
                ManualIndexChange = _beforeIndex == null ? null : new(IndexChangeNote, _beforeIndex, _afterIndex!)
            };
            ExperimentValidation.Validate(definition);
            long generation = ++_generation;
            var progress = new Progress<ExperimentProgress>(p => { if (generation == _generation && IsBusy) Status = $"{p.State} · {p.Completed}/{p.Total}；每查询 30 秒，总预算 600 秒，结果 10000 行/4 MiB。"; });
            var report = await _runner.RunAsync(Connection(password), definition, progress, cancellation.Token);
            ++_generation; Apply(report);
        }
        catch (JsonException) { Status = "参数 JSON 无效；未开始实验。"; Logger.Event(LogLevel.Error, "EXPERIMENT_PARAMETER_JSON", "实验参数配置无效。"); }
        catch (Exception ex) { Status = ExceptionPolicy.IsExpected(ex) ? ExceptionPolicy.Describe(ex, "Experiment.Validate") : ExperimentErrors.Record(ex); }
        finally { ++_generation; _cancellation = null; IsBusy = false; }
    }
    private long _generation;
    private void Apply(ExperimentReport report)
    {
        _report = report; Samples.Clear(); foreach (var sample in report.Samples) Samples.Add(sample);
        SelectedSample = Samples.FirstOrDefault();
        Status = $"{report.State} · {report.Samples.Count(s => s.Status == ExperimentSampleStatus.Completed)}/{report.Samples.Length} 完整样本；UTC {report.FinishedUtc:u}\n" + string.Join("\n", report.Notices);
        Summary = string.Join("\n\n", ExperimentStatistics.Compare(report).Select(c => $"参数组 {c.ParameterIndex + 1}：{c.Comparability}\n客户端 ms：A 中位数 {c.ClientA.Median:0.###} / IQR {c.ClientA.Iqr:0.###} / 范围 {c.ClientA.Minimum:0.###}～{c.ClientA.Maximum:0.###}；B 中位数 {c.ClientB.Median:0.###} / IQR {c.ClientB.Iqr:0.###} / 范围 {c.ClientB.Minimum:0.###}～{c.ClientB.Maximum:0.###}\nCPU ms 中位数 A {c.CpuA.Median} / B {c.CpuB.Median}；逻辑读中位数 A {c.ReadsA.Median} / B {c.ReadsB.Median}\n{string.Join("；", c.Reasons)}"));
        OnPropertyChanged(nameof(Report)); OnPropertyChanged(nameof(ReportDescription)); OnPropertyChanged(nameof(SemanticEvidence)); OnPropertyChanged(nameof(ArchivedDefinition));
    }
    public void Cancel()
    {
        try { _cancellation?.Cancel(); }
        catch (Exception ex) { Status = ExceptionPolicy.Describe(ex, "Experiment.Cancel", _reporter); }
    }

    public Task ImportAsync(string path) => RunFileOperationAsync("Experiment.Import", async token =>
    {
        var report = await Task.Run(() => _files.Load(path, token), token);
        token.ThrowIfCancellationRequested();
        Apply(report);
    });

    public Task SaveAsync(string path, string? reviewedPreview = null)
    {
        var report = _report;
        if (report == null) return Task.CompletedTask;
        return RunFileOperationAsync("Experiment.Save", async token =>
        {
            if (reviewedPreview == null) await Task.Run(() => _files.Save(path, report, token), token);
            else await Task.Run(() => _files.SaveSummary(path, report, reviewedPreview, token), token);
            // A completed atomic publication stays successful even if Cancel arrives afterwards.
            Status = "保存成功；已有文件不会覆盖。";
        });
    }

    public Task ImportIndexEvidenceAsync(string path, bool before) => RunFileOperationAsync("Experiment.ImportIndex", async token =>
    {
        var capture = await Task.Run(() => _files.LoadIndex(path, token), token);
        token.ThrowIfCancellationRequested();
        if (before) _beforeIndex = capture; else _afterIndex = capture;
        OnPropertyChanged(nameof(IndexEvidenceDescription));
    });

    private async Task RunFileOperationAsync(string operation, Func<CancellationToken, Task> action)
    {
        if (IsBusy) return;
        using var cancellation = new CancellationTokenSource();
        _cancellation = cancellation;
        using var context = LogContext.BeginOperation(operation);
        IsBusy = true;
        Logger.Event(LogLevel.Debug, "EXPERIMENT_FILE_START", "开始实验档案操作。");
        try
        {
            await action(cancellation.Token);
            Logger.Event(LogLevel.Debug, "EXPERIMENT_FILE_COMPLETE", "实验档案操作完成。");
        }
        catch (OperationCanceledException ex) when (cancellation.IsCancellationRequested)
        {
            ExceptionPolicy.Describe(ex, operation, _reporter);
            Status = "操作已取消；保留原有实验及索引证据。";
        }
        catch (Exception ex) { Status = ExceptionPolicy.Describe(ex, operation, _reporter); }
        finally { _cancellation = null; IsBusy = false; }
    }
}

// Internal I/O seams keep tests on the same ViewModel path used by the window.
internal sealed class ExperimentFileOperations
{
    public Func<string, CancellationToken, Task<ExperimentReport>> Load { get; init; } = ExperimentArchive.LoadAsync;
    public Func<string, ExperimentReport, CancellationToken, Task> Save { get; init; } = ExperimentArchive.SaveAsync;
    public Func<string, ExperimentReport, string, CancellationToken, Task> SaveSummary { get; init; } = ExperimentArchive.SaveReviewedSummaryAsync;
    public Func<string, CancellationToken, Task<EvidenceCapture>> LoadIndex { get; init; } = EvidenceArchive.LoadAsync;
}
