using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using SqlXmlAnalyzer.Core.Diagnostics;
using SqlXmlAnalyzer.Core.Reporting;

namespace SqlXmlAnalyzer.CrashProbe;

/// <summary>Automates controls in the actual production window. This is not a claim of human keyboard/mouse sign-off.</summary>
internal static class OfflineWorkspaceProbe
{
    private static readonly List<object> Steps = [];
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    internal static int Run(string directory)
    {
        string assemblyPath = File.ReadAllText(Path.Combine(directory, "product-path.txt"));
        Logger.Initialize(customLogFilePath: Path.Combine(directory, "application.log"));
        AssemblyLoadContext.Default.Resolving += (_, name) =>
        {
            string path = Path.Combine(Path.GetDirectoryName(assemblyPath)!, name.Name + ".dll");
            return File.Exists(path) ? AssemblyLoadContext.Default.LoadFromAssemblyPath(path) : null;
        };
        Assembly assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(assemblyPath);
        var app = (Application)Activator.CreateInstance(assembly.GetType("SqlXmlAnalyzer.App", true)!)!;
        app.GetType().GetMethod("InitializeComponent")!.Invoke(app, null);
        // Class handlers run before the view's instance Loaded handler. Redirect
        // its preference store before any user preferences could be read/migrated.
        EventManager.RegisterClassHandler(typeof(UserControl), FrameworkElement.LoadedEvent, new RoutedEventHandler((sender, _) =>
        {
            if (sender.GetType().FullName != "SqlXmlAnalyzer.Views.PlanWorkspaceView") return;
            Type store = assembly.GetType("SqlXmlAnalyzer.Core.Services.PlanWorkspacePreferencesStore", true)!;
            sender.GetType().GetProperty("PreferencesStore")!.SetValue(sender,
                Activator.CreateInstance(store, Path.Combine(directory, "plan-workspace.json")));
        }));
        var startup = Stopwatch.StartNew();
        bool started = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        timer.Tick += async (_, _) =>
        {
            if (started) return;
            if (app.MainWindow?.IsVisible != true)
            {
                if (startup.Elapsed < TimeSpan.FromSeconds(30)) return;
                timer.Stop(); WriteResult(directory, false, "Production MainWindow did not become visible."); app.Shutdown(31); return;
            }
            started = true; timer.Stop();
            try { await Exercise(app, app.MainWindow, directory); WriteResult(directory, true, null); app.Shutdown(0); }
            catch (Exception exception)
            {
                try { Screenshot(app.MainWindow, Path.Combine(directory, "failed-window.png")); } catch (Exception) { }
                WriteResult(directory, false, exception.ToString()); app.Shutdown(32);
            }
        };
        timer.Start();
        // Dismiss only this process's known startup informational dialogs. Never
        // dismiss an error or an unrelated application's window.
        using var dialogs = new CancellationTokenSource();
        new Thread(() => DismissOwnStartupDialogs(directory, dialogs.Token)) { IsBackground = true }.Start();
        int result = app.Run();
        dialogs.Cancel();
        return result;
    }

    private static async Task Exercise(Application app, Window window, string directory)
    {
        window.WindowState = WindowState.Normal; window.Width = 1440; window.Height = 920;
        window.Left = 20; window.Top = 20; window.Activate();
        await Settle();
        string input = Path.Combine(directory, "offline-workspace.sqlplan");
        await (Task)window.GetType().GetMethod("AnalyzeFileAsync")!.Invoke(window, [input])!;
        await Settle();
        object vm = Get(window, "ViewModel"), workspace = Get(vm, "PlanWorkspace");
        var view = (FrameworkElement)Get(window, "PlanWorkspace");
        var mainTabs = (TabControl)Get(window, "MainTabControl");
        SelectTab((TabItem)mainTabs.Items[1]); await Settle();
        var statements = (ComboBox)view.FindName("StatementSelector");
        Require(statements.Items.Count == 3, "Production input must expose exactly three statement/query-plan choices.");
        await SelectItem(statements, 1);
        var selected = Get(workspace, "SelectedStatement");
        Require((int)Get(Get(Get(selected, "Statement"), "Key"), "StatementOrdinal") == 2, "Statement selector did not select statement 2.");
        var pane = (Expander)view.FindName("RightPanel");
        ((IExpandCollapseProvider)new ExpanderAutomationPeer(pane).GetPattern(PatternInterface.ExpandCollapse)).Expand();
        SelectTab((TabItem)view.FindName("OfflineFactsTab")); await Settle();
        string visible = VisibleText(view);
        Require(visible.Contains("@G2_PRIVATE_VALUE", StringComparison.Ordinal) && visible.Contains("NULL（已采集）", StringComparison.Ordinal)
            && visible.Contains("LCK_M_S", StringComparison.Ordinal) && visible.Contains("总等待 0 ms", StringComparison.Ordinal), "Actual facts controls did not render the expected parameter/NULL/wait evidence.");
        var graph = (FrameworkElement)view.FindName("PlanNodifyGraph");
        Require(((IEnumerable)Get(graph, "Nodes")).Cast<object>().Any(), "Production graph has no nodes for selected QueryPlan.");
        Screenshot(window, Path.Combine(directory, "01-query-facts.png"));
        Steps.Add(new { step = "open-and-select-queryplan", status = "Passed", interaction = "Production AnalyzeFileAsync + UIAutomation selection patterns", statementOrdinal = 2, renderedParameter = true, renderedNull = true, renderedWait = true, graphNodes = ((IEnumerable)Get(graph, "Nodes")).Cast<object>().Count() });

        var variants = (ComboBox)view.FindName("VariantNavigationSelector");
        ScrollFacts(view, 100); await Settle();
        Require(variants.Items.Count == 2, "Only the two statements with actual variant evidence should be navigable.");
        await SelectItem(variants, 1); await Settle();
        Require((int)Get(Get(Get(Get(workspace, "SelectedStatement"), "Statement"), "Key"), "StatementOrdinal") == 3, "Variant navigation did not select the corresponding production statement.");
        Require(VisibleText(view).Contains("仅子变体", StringComparison.Ordinal), "Actual relationship summary is not visible or invents a complete link.");
        Screenshot(window, Path.Combine(directory, "02-variant-navigation.png"));
        Steps.Add(new { step = "variant-navigation", status = "Passed", interaction = "UIAutomation ComboBoxItem selection", statementOrdinal = 3, relationship = Get(workspace, "VariantRelationshipSummary") });

        // Use the real history capture command and A/B buttons, not a separately
        // constructed comparison result or a direct ViewModel plan assignment.
        SelectTab((TabItem)mainTabs.Items[2]); await Settle();
        var comparison = (FrameworkElement)Get(window, "PlanComparisonWorkspace");
        Button capture = Descendants(comparison).OfType<Button>().Single(b => b.Content?.ToString()?.Contains("捕获当前计划", StringComparison.Ordinal) == true);
        Invoke(capture); await Settle();
        Invoke(capture); await Settle();
        var history = (ListView)comparison.FindName("TuningHistoryListView");
        Require(history.Items.Count == 2, "Isolated history should contain the two captures made by this probe.");
        await SelectItem(history, 0); Invoke((Button)comparison.FindName("SetSelectedPlanA")); await Settle();
        await SelectItem(history, 1); Invoke((Button)comparison.FindName("SetSelectedPlanB"));
        var deadline = Stopwatch.StartNew();
        while ((TryGet(vm, "Comparison") == null || !(bool)Get(vm, "CompareVisible")) && deadline.Elapsed < TimeSpan.FromSeconds(15)) await Settle();
        await Settle();
        Require(TryGet(vm, "Comparison") != null, "Production A/B comparison did not finish.");
        Require((bool)Get(vm, "CompareVisible"), "Comparison controls did not become visible.");
        Screenshot(window, Path.Combine(directory, "03-comparison.png"));
        Steps.Add(new { step = "production-comparison", status = "Passed", interaction = "UIAutomation capture/A/B buttons", historyCount = history.Items.Count, summary = Get(vm, "ComparisonSummary") });

        SelectTab((TabItem)mainTabs.Items[1]); await Settle();
        await SelectItem(statements, 1); SelectTab((TabItem)view.FindName("OfflineFactsTab")); ScrollFacts(view, 0); await Settle();
        window.GetType().GetMethod("ShowDiagnosticReport", Members)!.Invoke(window, ["json"]);
        await Settle();
        Window reportWindow = app.Windows.Cast<Window>().Single(w => w.GetType().FullName == "SqlXmlAnalyzer.Views.ReportReviewWindow");
        Require(reportWindow.IsVisible, "Production report preview window is not visible.");
        object reportVm = reportWindow.DataContext;
        Require((bool)Get(reportVm, "IsRedacted") && (bool)Get(reportVm, "CanExport"), "Default redacted report is not exportable.");
        var report = (DiagnosticReport)Get(reportVm, "Report");
        Require(report.Scope == "B1/S2/Q1", "Report preview captured the wrong selected QueryPlan.");
        Require(report.Facts.Any(f => f.Name.EndsWith("/RuntimeState", StringComparison.Ordinal) && f.Value == "Null"), "Report lost parameter NULL state.");
        Require(report.Facts.Any(f => f.Name.EndsWith("/Milliseconds", StringComparison.Ordinal) && f.Value == "0"), "Report lost collected zero wait.");
        Require(report.Facts.Any(f => f.Name.EndsWith("/RelationshipState", StringComparison.Ordinal) && f.Value == "VariantOnly"), "Report lost variant relationship state.");
        string export = Path.Combine(directory, "selected-report.json");
        await (Task)reportVm.GetType().GetMethod("ExportAsync")!.Invoke(reportVm, [export, CancellationToken.None])!;
        await Settle();
        var saveButton = (Button)reportWindow.FindName("SaveReport");
        string exportedStatus = Get(reportVm, "Status").ToString()!;
        var repaint = Stopwatch.StartNew();
        while ((!saveButton.IsEnabled || !VisibleText(reportWindow).Contains(exportedStatus, StringComparison.Ordinal))
            && repaint.Elapsed < TimeSpan.FromSeconds(3)) await Settle();
        Require(saveButton.IsEnabled && VisibleText(reportWindow).Contains(exportedStatus, StringComparison.Ordinal), "Actual report controls did not reflect completed export.");
        await reportWindow.Dispatcher.InvokeAsync(reportWindow.UpdateLayout, DispatcherPriority.Render);
        await Task.Delay(500);
        string payload = File.ReadAllText(export);
        Require(payload.Length > 0 && !payload.Contains("G2_PRIVATE_VALUE", StringComparison.Ordinal), "Export contains raw private parameter/SQL text.");
        Require(((TextBlock)reportWindow.FindName("ReportScope")).Text.Contains("B1/S2/Q1", StringComparison.Ordinal), "Actual report scope label does not match export.");
        Screenshot(reportWindow, Path.Combine(directory, "04-redacted-report.png"));
        Steps.Add(new { step = "production-report-preview-and-export", status = "Passed", interaction = "Production ShowDiagnosticReport + ReportReviewViewModel.ExportAsync (file destination supplied by probe)", scope = report.Scope, redacted = report.IsRedacted, bytes = new FileInfo(export).Length, exportStatus = exportedStatus, actualStatusControlUpdated = true, rawMarkerAbsent = true });
        reportWindow.Close();
        // Capture runtime DPI and user-surface boundaries explicitly. No DPI matrix
        // or human physical-input claim can be inferred from this automated run.
        var dpi = VisualTreeHelper.GetDpi(window);
        File.WriteAllText(Path.Combine(directory, "display.json"), JsonSerializer.Serialize(new
        {
            ProcessId = Environment.ProcessId, WindowHandle = new WindowInteropHelper(window).Handle.ToInt64(),
            Win32Dpi = GetDpiForWindow(new WindowInteropHelper(window).Handle), dpi.DpiScaleX, dpi.DpiScaleY,
            window.ActualWidth, window.ActualHeight, Interaction = "Automated real WPF windows and UIAutomation peers",
            HumanKeyboardMouseSignoff = false, MultiplePhysicalDpiSignoff = false,
            IsolatedPreferences = Path.Combine(directory, "plan-workspace.json"), IsolatedHistoryCount = history.Items.Count
        }, JsonOptions));
    }

    private static async Task SelectItem(Selector selector, int index)
    {
        Require(selector.IsVisible && selector.IsEnabled, "Target selector is not visible/enabled: " + selector.Name);
        var parentPeer = UIElementAutomationPeer.CreatePeerForElement(selector) as SelectorAutomationPeer
            ?? throw new InvalidOperationException("UIAutomation selector peer unavailable.");
        IExpandCollapseProvider? expansion = parentPeer.GetPattern(PatternInterface.ExpandCollapse) as IExpandCollapseProvider;
        expansion?.Expand();
        if (selector is ListBox list) list.ScrollIntoView(selector.Items[index]);
        await Settle(); selector.UpdateLayout();
        var peer = parentPeer.GetChildren()?.OfType<ItemAutomationPeer>().SingleOrDefault(p => ReferenceEquals(p.Item, selector.Items[index]))
            ?? throw new InvalidOperationException("UIAutomation item peer unavailable.");
        var selection = peer.GetPattern(PatternInterface.SelectionItem) as ISelectionItemProvider
            ?? throw new InvalidOperationException("UIAutomation selection pattern unavailable.");
        selection.Select(); expansion?.Collapse(); await Settle();
        Require(selector.SelectedIndex == index, "UIAutomation selection did not reach requested item.");
    }
    private static void SelectTab(TabItem item)
    {
        var owner = ItemsControl.ItemsControlFromItemContainer(item) as TabControl
            ?? throw new InvalidOperationException("Production tab has no owning TabControl.");
        var peer = new TabItemAutomationPeer(item, new TabControlAutomationPeer(owner));
        ((ISelectionItemProvider)peer.GetPattern(PatternInterface.SelectionItem)).Select();
    }
    private static void ScrollFacts(FrameworkElement view, double percent)
    {
        var scroll = (ScrollViewer)((TabItem)view.FindName("OfflineFactsTab")).Content;
        var provider = new ScrollViewerAutomationPeer(scroll).GetPattern(PatternInterface.Scroll) as IScrollProvider;
        if (provider?.VerticallyScrollable == true) provider.SetScrollPercent(-1, percent);
    }
    private static void Invoke(Button button)
    {
        Require(button.IsVisible && button.IsEnabled, "Target button is not visible/enabled: " + button.Name);
        ((IInvokeProvider)new ButtonAutomationPeer(button).GetPattern(PatternInterface.Invoke)).Invoke();
    }
    private static async Task Settle()
    {
        await Application.Current.Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        await Task.Delay(120);
    }
    private static object Get(object value, string name) => TryGet(value, name) ?? throw new InvalidOperationException("Missing production member: " + value.GetType().Name + "." + name);
    private static object? TryGet(object value, string name) => value.GetType().GetProperty(name, Members)?.GetValue(value);
    private static IEnumerable<DependencyObject> Descendants(DependencyObject value)
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(value); i++)
        { var child = VisualTreeHelper.GetChild(value, i); yield return child; foreach (var nested in Descendants(child)) yield return nested; }
    }
    private static string VisibleText(DependencyObject value) => string.Join("\n", Descendants(value).OfType<FrameworkElement>().Where(e => e.IsVisible)
        .Select(e => e is TextBlock block ? block.Text : e is TextBox box ? box.Text : ""));
    private static void Require(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static void WriteResult(string directory, bool passed, string? error) => File.WriteAllText(Path.Combine(directory, "offline-workspace-result.json"),
        JsonSerializer.Serialize(new { schemaVersion = 1, status = passed ? "Passed" : "Failed", processId = Environment.ProcessId, completedUtc = DateTimeOffset.UtcNow, steps = Steps, error,
            acceptanceKind = "AutomatedProductionWindow", humanKeyboardMouseSignoff = false, multiplePhysicalDpiSignoff = false }, JsonOptions));

    private static void Screenshot(Window window, string path)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        var rect = new Rect();
        Require(hwnd != IntPtr.Zero && GetWindowRect(hwnd, out rect), "Window handle/rectangle unavailable for capture.");
        int width = rect.Right - rect.Left, height = rect.Bottom - rect.Top;
        IntPtr dc = GetWindowDC(hwnd), memory = CreateCompatibleDC(dc), bitmap = CreateCompatibleBitmap(dc, width, height), old = SelectObject(memory, bitmap);
        try
        {
            Require(PrintWindow(hwnd, memory, 2), "PrintWindow failed for the owned production window.");
            var image = Imaging.CreateBitmapSourceFromHBitmap(bitmap, IntPtr.Zero, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(image));
            using var stream = File.Create(path); encoder.Save(stream);
        }
        finally { SelectObject(memory, old); DeleteObject(bitmap); DeleteDC(memory); ReleaseDC(hwnd, dc); }
    }
    private static void DismissOwnStartupDialogs(string directory, CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out uint owner); if (owner != Environment.ProcessId) return true;
                var title = new System.Text.StringBuilder(256); GetWindowText(hwnd, title, title.Capacity);
                if (title.ToString() is not ("规则配置警告" or "上次运行诊断")) return true;
                IntPtr button = IntPtr.Zero;
                EnumChildWindows(hwnd, (child, _) => { if (GetDlgCtrlID(child) == 1) button = child; return true; }, IntPtr.Zero);
                if (button == IntPtr.Zero) return true;
                File.AppendAllText(Path.Combine(directory, "startup-dialogs.txt"), title + Environment.NewLine);
                PostMessage(hwnd, 0x0111, new IntPtr(1), button); return true;
            }, IntPtr.Zero);
            Thread.Sleep(50);
        }
    }
    private delegate bool EnumWindowsCallback(IntPtr hwnd, IntPtr parameter);
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern IntPtr GetWindowDC(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
    [DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr hwnd, IntPtr dc, uint flags);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleBitmap(IntPtr dc, int width, int height);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr value);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr value);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumWindowsCallback callback, IntPtr parameter);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(IntPtr hwnd, System.Text.StringBuilder text, int count);
    [DllImport("user32.dll")] private static extern int GetDlgCtrlID(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr wparam, IntPtr lparam);
}
