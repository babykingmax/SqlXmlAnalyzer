using System.ComponentModel;
using System.Windows;
using System.Windows.Media;
using System.Xml.Linq;

namespace SqlXmlAnalyzer
{
    public class PlanNodeViewModel : INotifyPropertyChanged
    {
        private bool _compactNode;
        public bool CompactNode
        {
            get => _compactNode;
            set
            {
                if (_compactNode == value) return;
                _compactNode = value;
                OnPropertyChanged(nameof(CompactNode)); OnPropertyChanged(nameof(CardWidth)); OnPropertyChanged(nameof(CardHeight));
                OnPropertyChanged(nameof(DisplayHeight)); OnPropertyChanged(nameof(StandardCardVisibility)); OnPropertyChanged(nameof(CompactCardVisibility));
            }
        }
        public double CardWidth => (CompactNode ? Core.Services.PlanGraphNodeMetrics.Compact : Core.Services.PlanGraphNodeMetrics.Standard).Width;
        public double CardHeight => (CompactNode ? Core.Services.PlanGraphNodeMetrics.Compact : Core.Services.PlanGraphNodeMetrics.Standard).Height;
        public double DisplayHeight => CardHeight + (HiddenInputNodes > 0 ? Core.Services.PlanGraphNodeMetrics.BoundaryHeight : 0);
        public Visibility StandardCardVisibility => CompactNode ? Visibility.Collapsed : Visibility.Visible;
        public Visibility CompactCardVisibility => CompactNode ? Visibility.Visible : Visibility.Collapsed;
        public string CompactObjectDisplay => NodeObjectDisplay is not ("" or "—") ? NodeObjectDisplay
            : LogicalOp != PhysicalOp ? LogicalOp : "";
        private int _hiddenInputNodes;
        public int HiddenInputNodes
        {
            get => _hiddenInputNodes;
            set
            {
                if (_hiddenInputNodes == value) return;
                _hiddenInputNodes = value;
                OnPropertyChanged(nameof(HiddenInputNodes)); OnPropertyChanged(nameof(BoundaryLabel));
                OnPropertyChanged(nameof(BoundaryVisibility)); OnPropertyChanged(nameof(DisplayHeight));
            }
        }
        public string BoundaryLabel => $"另有 {HiddenInputNodes} 个节点 ›";
        public Visibility BoundaryVisibility => HiddenInputNodes > 0 ? Visibility.Visible : Visibility.Collapsed;
        private DiagramViewMode _viewMode = DiagramViewMode.CostPercent;
        public DiagramViewMode ViewMode
        {
            get => _viewMode;
            set
            {
                _viewMode = value;
                OnPropertyChanged(nameof(ViewMode));
                OnPropertyChanged(nameof(PrimaryDisplayValue));
                OnPropertyChanged(nameof(PrimaryMetricHelp));
            }
        }

        private PlanColorMode _colorMode = PlanColorMode.TotalCost;
        public PlanColorMode ColorMode
        {
            get => _colorMode;
            set
            {
                _colorMode = value;
                OnPropertyChanged(nameof(ColorMode));
                OnPropertyChanged(nameof(ActivePercent));
                OnPropertyChanged(nameof(DynamicBackgroundBrush));
                OnPropertyChanged(nameof(DynamicBorderBrush));
                OnPropertyChanged(nameof(DynamicBorderThickness));
                OnPropertyChanged(nameof(PrimaryDisplayValue));
                OnPropertyChanged(nameof(PrimaryMetricHelp));
                OnPropertyChanged(nameof(CostBadgeBrush));
                OnPropertyChanged(nameof(CostBadgeForeground));
            }
        }

        public double ActivePercent
        {
            get
            {
                return ColorMode switch
                {
                    PlanColorMode.TotalCost => CostPercent,
                    PlanColorMode.CpuCost => CpuPercent,
                    PlanColorMode.IoCost => IoPercent,
                    _ => CostPercent
                };
            }
        }

        public double AvgRowSizeNum { get; set; }
        public double EstimatedCPUCostNum { get; set; }
        public double EstimatedIOCostNum { get; set; }
        public double CpuPercent { get; set; }
        public double IoPercent { get; set; }

        public string NodeId { get; set; } = "?";
        public Core.Models.PlanOperatorKey? Identity { get; set; }
        public Core.Models.PlanOperatorFacts? Facts { get; set; }
        public Core.Rules.PlanDiagnosticReport? Diagnostics { get; set; }
        public Core.Services.OperatorDiagnosticPresentation? OperatorDiagnostics { get; set; }
        public string OperatorNotices { get; set; } = "";
        public Core.Models.PlanLocation? SourceLocation { get; set; }
        public System.Collections.Generic.IReadOnlyList<Core.Models.SqlObjectReference> ObjectReferences { get; set; } = System.Array.Empty<Core.Models.SqlObjectReference>();
        public string SelectionKey => Identity?.ToString() ?? NodeId;
        public string PhysicalOp { get; set; } = "Unknown";
        public string LogicalOp { get; set; } = "";
        public double Cost { get; set; }
        public double OwnCost { get; set; }
        public double SubtreeCost { get; set; }
        public int CostPercent { get; set; }
        public string EstRows { get; set; } = "0";
        public double EstRowsNum { get; set; }
        public string ActualRows { get; set; } = "N/A";
        // True only when every runtime counter for this operator has valid output rows, including zero.
        public bool HasActualRows { get; set; }
        public double ActualRowsNum { get; set; }
        public string ObjectDetails { get; set; } = "";

        public double X { get; set; }
        public double Y { get; set; }
        public double SubtreeWidth { get; set; }
        public Geometry? IconGeometry { get; set; }
        public Brush? IconBrush { get; set; }

        public string OperatorType { get; set; } = "Other";
        public bool? IsParallel { get; set; }
        public string ParallelDisplay => IsParallel?.ToString() ?? "N/A";
        public string Warnings { get; set; } = "";
        public string DiagnosticStatusText { get; set; } = "";
        private static readonly Core.Services.PlanGraphCostVisualService CostVisualService = new();
        private static readonly Core.Services.PlanGraphNodeDisplayService NodeDisplayService = new();
        private static readonly Core.Services.PlanGraphOperatorVisualService OperatorVisualService = new();
        private static readonly Core.Services.PlanGraphRowSkewService RowSkewService = new();

        private SqlXmlAnalyzer.Core.Models.MissingIndexSuggestion? _associatedSuggestion;
        public SqlXmlAnalyzer.Core.Models.MissingIndexSuggestion? AssociatedSuggestion
        {
            get => _associatedSuggestion;
            set
            {
                if (_associatedSuggestion != value)
                {
                    _associatedSuggestion = value;
                    OnPropertyChanged(nameof(AssociatedSuggestion));
                    OnPropertyChanged(nameof(HasIndexRecommendation));
                    OnPropertyChanged(nameof(MissingIndexOverlayVisible));
                    OnPropertyChanged(nameof(MissingIndexTooltip));
                }
            }
        }

        public bool HasIndexRecommendation => _associatedSuggestion != null;
        public string MissingIndexOverlayVisible => HasIndexRecommendation ? "Visible" : "Collapsed";
        public string MissingIndexTooltip => _associatedSuggestion != null
            ? $"\u5305\u542b\u7d22\u5f15\u63a8\u8350:\n{_associatedSuggestion.CreateIndexStatement}\n\n\u70b9\u51fb\u5728\u6b64\u8868\u4e0a\u6253\u5f00\u7d22\u5f15\u4f18\u5316\u6c99\u76d2\u6a21\u62df\u3002"
            : string.Empty;

        public XElement? RawElement { get; set; }

        public double ActualRecost { get; set; }
        public string ExecutionMode { get; set; } = "N/A";
        public string ActualRowsRead { get; set; } = "N/A";
        public string EstimatedRowsToBeRead { get; set; } = "";
        public string EstimatedIOCost { get; set; } = "";
        public string EstimatedCPUCost { get; set; } = "";
        public string ActualExecutions { get; set; } = "";
        public string EstimatedExecutions { get; set; } = "";
        public string EstimatedOperatorCost { get; set; } = "";
        public string EstimatedSubtreeCostStr { get; set; } = "";
        public string EstimatedRowSize { get; set; } = "";
        public string ActualDataSize { get; set; } = "";
        public string EstimatedDataSize { get; set; } = "";
        public string ActualRebinds { get; set; } = "0";
        public string ActualRewinds { get; set; } = "0";
        public string Ordered { get; set; } = "N/A";
        public string DatabaseName { get; set; } = "";
        public string TableName { get; set; } = "";
        public string IndexName { get; set; } = "";
        public string SeekPredicates { get; set; } = "";
        public string Predicate { get; set; } = "";
        public string OutputList { get; set; } = "";

        public string Partitioned { get; set; } = "False";
        public string PartitionCount { get; set; } = "";
        public string PartitionRange { get; set; } = "";

        public bool IsFullPartitionScan => NodeDisplayService.IsFullPartitionScan(Partitioned, PartitionCount, PartitionRange);
        public string PartitionRangeColor => NodeDisplayService.GetPartitionRangeColor(Partitioned, PartitionCount, PartitionRange);
        public string PartitionLabelColor => NodeDisplayService.GetPartitionLabelColor(Partitioned, PartitionCount, PartitionRange);

        public string HasSeekPredicates => NodeDisplayService.GetTextVisibility(SeekPredicates);
        public string HasPredicate => NodeDisplayService.GetTextVisibility(Predicate);
        public string HasOutputList => NodeDisplayService.GetTextVisibility(OutputList);
        public string HasPartitionInfo => NodeDisplayService.GetPartitionInfoVisibility(Partitioned);

        public string NodeSeverity { get; set; } = "Info";
        public string NodeSeverityColor => NodeDisplayService.GetNodeSeverityColor(NodeSeverity);
        public string NodeSeverityBorderThickness => NodeDisplayService.GetNodeSeverityBorderThickness(NodeSeverity);

        private bool _isCollapsed;
        public bool IsCollapsed
        {
            get => _isCollapsed;
            set
            {
                _isCollapsed = value;
                OnPropertyChanged(nameof(IsCollapsed));
                OnPropertyChanged(nameof(CollapseButtonText));
                OnPropertyChanged(nameof(CollapseActionLabel));
            }
        }

        public string CollapseButtonText => IsCollapsed ? "+" : "−";
        public string CollapseActionLabel => IsCollapsed ? "展开子树" : "折叠子树";

        private bool _isVisible = true;
        public bool IsVisible
        {
            get => _isVisible;
            set
            {
                if (_isVisible == value) return;
                _isVisible = value;
                OnPropertyChanged(nameof(IsVisible));
            }
        }

        private bool _hasChildren;
        public bool HasChildren
        {
            get => _hasChildren;
            set
            {
                _hasChildren = value;
                OnPropertyChanged(nameof(HasChildren));
                OnPropertyChanged(nameof(CollapseButtonVisibility));
            }
        }

        public string CollapseButtonVisibility => NodeDisplayService.GetBooleanVisibility(HasChildren);

        private Point _location;
        public Point Location { get => _location; set { _location = value; OnPropertyChanged(nameof(Location)); } }

        public string LogicalOpSuffix => string.IsNullOrEmpty(LogicalOp) || LogicalOp == PhysicalOp ? "" : $"({LogicalOp})";

        public string PrimaryDisplayValue
        {
            get
            {
                return ViewMode switch
                {
                    DiagramViewMode.CostPercent => ColorMode switch
                    {
                        PlanColorMode.TotalCost => Facts != null && !Facts.OwnCost.IsAvailable ? "估算成本 N/A" : $"估算成本 {CostPercent}%",
                        PlanColorMode.CpuCost => Facts != null && !Facts.EstimatedCpuCost.IsAvailable ? "估算 CPU N/A" : $"估算 CPU {CpuPercent:F1}%",
                        PlanColorMode.IoCost => Facts != null && !Facts.EstimatedIoCost.IsAvailable ? "估算 I/O N/A" : $"估算 I/O {IoPercent:F1}%",
                        _ => $"Cost: {CostPercent}%"
                    },
                    DiagramViewMode.CpuIo => $"估算 CPU {EstimatedCPUCost} / I/O {EstimatedIOCost}",
                    DiagramViewMode.Rows => $"实 {ComparableActualRowsDisplay} / 估 {EstimatedRowsDisplay} · {RowEstimateRatioDisplay}",
                    _ => $"{CostPercent}%"
                };
            }
        }

        public string ActualRowsDisplay => HasActualRows && !string.IsNullOrEmpty(ActualRows) ? ActualRows : "N/A";

        public Brush DynamicBackgroundBrush
        {
            get
            {
                Core.Services.PlanGraphCostVisualStyle style =
                    CostVisualService.GetStyle(ActivePercent);
                return new LinearGradientBrush(
                    CreateColor(style.BackgroundTopColorHex),
                    CreateColor(style.BackgroundBottomColorHex),
                    90.0);
            }
        }

        public Brush DynamicBorderBrush
        {
            get
            {
                Core.Services.PlanGraphCostVisualStyle style =
                    CostVisualService.GetStyle(ActivePercent);
                return CreateBrush(style.BorderColorHex);
            }
        }

        public Thickness DynamicBorderThickness =>
            new(CostVisualService.GetStyle(ActivePercent).BorderThickness);

        private static Color CreateColor(string colorHex)
        {
            object? converted = ColorConverter.ConvertFromString(colorHex);
            return converted is Color color
                ? color
                : Colors.Transparent;
        }

        private static Brush CreateBrush(string colorHex)
            => new SolidColorBrush(CreateColor(colorHex));

        public Brush AccentBrush =>
            CreateBrush(OperatorVisualService.GetStyle(OperatorType).AccentColorHex);

        public string OperatorGeometry =>
            OperatorVisualService.GetStyle(OperatorType).GeometryData;

        public Brush CostBadgeBrush =>
            CreateBrush(CostVisualService.GetStyle(ActivePercent).BadgeBackgroundColorHex);

        public Brush CostBadgeForeground =>
            CreateBrush(CostVisualService.GetStyle(ActivePercent).BadgeForegroundColorHex);

        public Brush ActualRowsBrush
        {
            get
            {
                if (!HasComparableRows) return Brushes.DimGray;

                Core.Services.PlanGraphRowSkewResult result =
                    RowSkewService.Analyze(ComparableRows, EstRowsNum);

                return result.BrushKey switch
                {
                    Core.Services.PlanGraphRowSkewBrushKey.DarkRed => Brushes.DarkRed,
                    Core.Services.PlanGraphRowSkewBrushKey.DarkOrange => Brushes.DarkOrange,
                    Core.Services.PlanGraphRowSkewBrushKey.HealthyGreen => new SolidColorBrush(Color.FromRgb(0x2E, 0x7D, 0x32)),
                    _ => Brushes.DimGray
                };
            }
        }

        public string SkewWarning =>
            HasComparableRows ? RowSkewService.Analyze(ComparableRows, EstRowsNum).Warning : string.Empty;

        public bool HasComparableRows => Facts == null ? HasActualRows && double.IsFinite(ActualRowsNum) && double.IsFinite(EstRowsNum) && EstRowsNum >= 0 : Facts.EstimatedRows.IsAvailable && Facts.RowsPerExecution.IsAvailable;
        private double ComparableRows => Facts == null ? ActualRowsNum : (double)(Facts.RowsPerExecution.Value ?? 0);
        public double? ComparableActualRows => Facts == null
            ? HasActualRows && double.IsFinite(ActualRowsNum) ? ActualRowsNum : null
            : Facts.RowsPerExecution.IsAvailable ? ComparableRows : null;

        public string ObjectDisplay => !string.IsNullOrWhiteSpace(TableName)
            ? TableName + (string.IsNullOrWhiteSpace(IndexName) ? "" : " · " + IndexName)
            : string.IsNullOrWhiteSpace(ObjectDetails) ? "—" : ObjectDetails;
        public string NodeObjectDisplay
        {
            get
            {
                var identity = ObjectReferences.FirstOrDefault()?.Identity;
                if (!string.IsNullOrWhiteSpace(identity?.Object))
                    return (string.IsNullOrWhiteSpace(identity.Schema) ? "" : Core.Models.SqlObjectIdentity.Quote(identity.Schema) + ".")
                        + Core.Models.SqlObjectIdentity.Quote(identity.Object);
                if (!string.IsNullOrWhiteSpace(TableName) && !string.Equals(TableName.Trim(), "Unknown", StringComparison.OrdinalIgnoreCase))
                    return TableName;
                return "—";
            }
        }
        public string EstimatedRowsDisplay => Facts != null && !Facts.EstimatedRows.IsAvailable ? "N/A"
            : FormatComparisonRows(EstRowsNum);
        public string ComparableActualRowsDisplay => ComparableActualRows is { } rows
            ? FormatComparisonRows(rows) : "N/A";
        public double? RowEstimateRatio => !HasComparableRows || EstRowsNum <= 0 ? null : ComparableRows / EstRowsNum;
        public string RowEstimateRatioDisplay => !HasComparableRows ? "N/A"
            : EstRowsNum == 0 ? (ComparableRows == 0 ? "均为 0" : "估算为 0")
            : FormatComparisonRatio(RowEstimateRatio!.Value);
        private static string FormatComparisonRows(double value) => value > 0 && value < 1
            ? value.ToString("G3", System.Globalization.CultureInfo.InvariantCulture)
            : Core.Services.PlanGraphMetricService.FormatNumber(value);
        private static string FormatComparisonRatio(double ratio) => (ratio > 0 && ratio < 0.01 || ratio >= 100000
            ? ratio.ToString("0.##E+0", System.Globalization.CultureInfo.InvariantCulture)
            : ratio.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture)) + "×";
        public string RowComparisonHelp => $"每次执行：实际 {ComparableActualRowsDisplay} / 估算 {EstimatedRowsDisplay}；实际÷估算 {RowEstimateRatioDisplay}。实际总输出行：{ActualRowsDisplay}。";
        public string PrimaryMetricHelp => ViewMode switch
        {
            DiagramViewMode.Rows => RowComparisonHelp,
            DiagramViewMode.CpuIo => $"{PrimaryDisplayValue}。SQL Server 优化器的估算成本单位，不是实测耗时。",
            _ => ColorMode switch
            {
                PlanColorMode.CpuCost => $"{PrimaryDisplayValue}。相对于当前计划中最大的单算子估算 CPU 成本，不是实测耗时。",
                PlanColorMode.IoCost => $"{PrimaryDisplayValue}。相对于当前计划中最大的单算子估算 I/O 成本，不是实测耗时。",
                _ => $"{PrimaryDisplayValue}。自身估算成本 ÷ 当前计划中最大的估算子树成本，不是实测耗时。"
            }
        };
        private IReadOnlyList<Core.Rules.PlanDiagnostic> OwnedDiagnostics => OperatorDiagnostics?.OwnedFindings
            ?? (Diagnostics?.Diagnostics.Where(d => d.Scope == Core.Rules.RuleScope.Operator && d.Location.Operator != null
                && d.Location.Operator == Identity).ToArray() ?? []);
        public int DiagnosticCount => OwnedDiagnostics.Count;
        public string DiagnosticSummary => DiagnosticCount == 0 ? "无命中问题" : $"{DiagnosticCount} 个问题";
        public string DiagnosticBadgeText => $"{DiagnosticSeverity} {DiagnosticCount}";
        public string DiagnosticStatusSummary => OperatorDiagnostics?.StatusSummary ?? FirstSummaryLine(DiagnosticStatusText);
        public string TopDiagnosticSummary => OwnedDiagnostics.OrderByDescending(d => d.Severity).FirstOrDefault() is { } diagnostic
            ? FirstSummaryLine($"{diagnostic.Title}：{diagnostic.Summary}")
            : FirstSummaryLine(Warnings);
        private static string FirstSummaryLine(string text)
        {
            int end = text.IndexOfAny(new[] { '\r', '\n' });
            string line = end < 0 ? text : text[..end];
            return line.Length > 180 ? line[..177] + "…" : line;
        }
        public string DiagnosticBadgeVisibility => DiagnosticCount > 0 ? "Visible" : "Collapsed";
        public string DiagnosticSeverity => OwnedDiagnostics.Any(d => d.Severity.ToString() == "Critical") ? "严重"
            : OwnedDiagnostics.Any(d => d.Severity.ToString() == "Warning") ? "警告" : "提示";
        public double? ReadAmplification => Facts?.RowsRead.IsAvailable == true && Facts.OutputRows.IsAvailable && Facts.OutputRows.Value > 0
            ? (double)(Facts.RowsRead.Value!.Value / Facts.OutputRows.Value!.Value) : null;
        public string ReadAmplificationDisplay => ReadAmplification is { } value ? $"{value:0.##}×" : "N/A";

        public string HasObjectDetails => NodeDisplayService.GetTextVisibility(ObjectDetails);
        public string IsParallelVisible => NodeDisplayService.GetBooleanVisibility(IsParallel == true);
        public string HasWarningVisible => NodeDisplayService.GetTextVisibility(Warnings);
        public string HasDiagnosticStatusVisible => NodeDisplayService.GetTextVisibility(DiagnosticStatusText);
        public string HasExtraInfo => NodeDisplayService.GetExtraInfoVisibility(IsParallel == true, Warnings);

        public event PropertyChangedEventHandler? PropertyChanged;
        protected void OnPropertyChanged(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
