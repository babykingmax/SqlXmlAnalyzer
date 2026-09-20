using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using Microsoft.Extensions.DependencyInjection;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Abstractions;
using SqlXmlAnalyzer.Application;
using SqlXmlAnalyzer.Application.Services;
using SqlXmlAnalyzer.Analysis;
using SqlXmlAnalyzer.Refactoring;
using SqlXmlAnalyzer.Refactoring.Rules;
using SqlXmlAnalyzer.Core.Configuration;
using SqlXmlAnalyzer.Core.Diagnostics;
using Microsoft.Extensions.Logging;

namespace SqlXmlAnalyzer
{
    public partial class App : System.Windows.Application
    {
        public static IServiceProvider ServiceProvider { get; private set; } = null!;
        private GlobalExceptionHandlers? _exceptionHandlers;
        private CrashCaptureSession? _crashSession;
        private readonly FatalExceptionBoundary _fatalBoundary = new();

        protected override void OnStartup(StartupEventArgs e)
        {
            Logger.Initialize();
            using var operation = LogContext.BeginOperation("WPF.Startup");
            try { StartApplication(e); }
            catch (Exception exception)
            {
                // Keep the startup identity alive while recording failures from
                // initialization, including failures before a window exists.
                _fatalBoundary.Handle(exception, "WPF.Startup",
                    () => { foreach (Window window in Windows) window.IsEnabled = false; }, Shutdown);
            }
        }

        private void StartApplication(StartupEventArgs e)
        {
            _exceptionHandlers = new GlobalExceptionHandlers();
            _crashSession = CrashCaptureSession.Start();
            DispatcherUnhandledException += (_, args) =>
            {
                // Dispatcher has no operation-isolation proof: continuing can reuse corrupted state.
                args.Handled = true;
                _fatalBoundary.Handle(args.Exception, "WPF.DispatcherUnhandledException",
                    () => { foreach (Window window in Windows) window.IsEnabled = false; }, Shutdown);
            };
            base.OnStartup(e);

            var serviceCollection = new ServiceCollection();
            ConfigureServices(serviceCollection);
            ServiceProvider = serviceCollection.BuildServiceProvider();

            // ==================== CLI 验证模式 ====================
            if (Core.Services.CliService.HandleCommandLineArgs(e.Args))

            {
                Shutdown(Environment.ExitCode);
                return;
            }

            if (_crashSession == null)
                MessageBox.Show("进程外崩溃捕获器未就绪。请检查安装包中的 CrashHost 文件及调试器占用情况；详细原因见本地错误日志。", "诊断能力受限", MessageBoxButton.OK, MessageBoxImage.Warning);
            string crashRoot = _crashSession != null ? Path.GetDirectoryName(_crashSession.DirectoryPath)!
                : Path.Combine(ApplicationDataPaths.Root, "dumps");
            try
            {
                var interrupted = IncidentRetention.FindInterrupted(crashRoot);
                if (interrupted.Count > 0)
                    MessageBox.Show($"发现 {interrupted.Count} 起此前未正常结束的诊断记录。请在本地诊断目录检查；残片不代表转储成功。", "上次运行诊断", MessageBoxButton.OK, MessageBoxImage.Information);
            }
            catch (Exception exception) { Logger.Event(SqlXmlAnalyzer.LogLevel.Error, "DIAGNOSTIC_RECOVERY_FAILED", "无法读取上次运行状态。", exception); }

            var configurationResult = RuleConfigurationLoader.Load();
            if (configurationResult.Warnings.Count > 0)
            {
                MessageBox.Show(
                    string.Join(Environment.NewLine, configurationResult.Warnings),
                    "规则配置警告",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);
            }
            else if (!configurationResult.IsSuccess)
            {
                MessageBox.Show(
                    string.Join(Environment.NewLine, configurationResult.Errors) + Environment.NewLine
                        + "请打开左侧“规则配置”，修复配置或恢复默认草稿后应用。有效配置应用前不能分析执行计划。",
                    "规则配置错误",
                    MessageBoxButton.OK,
                    MessageBoxImage.Error);
            }

            var mainWindow = ServiceProvider.GetRequiredService<MainWindow>();
            if (e.Args.Length > 0 && File.Exists(e.Args[0]))
            {
                mainWindow.Loaded += (sender, args) =>
                {
                    mainWindow.AnalyzeFile(e.Args[0]);
                };
            }
            mainWindow.Show();
        }

        private void ConfigureServices(IServiceCollection services)
        {
            services.AddLogging(logging =>
            {
                logging.ClearProviders();
                logging.AddProvider(new ApplicationLoggerProvider());
                logging.SetMinimumLevel(Microsoft.Extensions.Logging.LogLevel.Trace);
            });
            services.AddSingleton<IUnexpectedErrorReporter>(UnexpectedErrorReporter.Shared);
            services.AddSingleton<RuleConfigurationSession>();
            services.AddSingleton<IFileHandler, PhysicalFileHandler>();
            services.AddSingleton<ISqlWritebackFileSystem, PhysicalSqlWritebackFileSystem>();
            services.AddSingleton<ISqlWritebackService, SqlWritebackService>();
            services.AddSingleton<IResultReporter>(sp => new ConsoleResultReporter { ShowSql = false });
            services.AddSingleton<IAnalysisEngine>(sp => new SqlXmlAnalysisEngine(ruleEngineFactory: () =>
            {
                var engine = new Core.Rules.RuleEngine(configuration: sp.GetRequiredService<RuleConfigurationSession>().Capture());
                engine.RegisterDefaultRules();
                return engine;
            }));
            services.AddSingleton<IRuleFilter, DefaultRuleFilter>();

            // Rules
            services.AddSingleton<ISqlRefactorRule, ConstantFoldingRefactorRule>();
            services.AddSingleton<ISqlRefactorRule, IsNullComparisonRefactorRule>();
            services.AddSingleton<ISqlRefactorRule, LeftOrSubstringRefactorRule>();
            services.AddSingleton<ISqlRefactorRule, TrimRefactorRule>();
            services.AddSingleton<ISqlRefactorRule, ImplicitConversionRefactorRule>();
            services.AddSingleton<ISqlRefactorRule, SubqueryToJoinRule>();
            services.AddSingleton<ISqlRefactorRule, ExistsToJoinRule>();
            services.AddSingleton<ISqlRefactorRule, TableVariableRefactorRule>();
            services.AddSingleton<ISqlRefactorRule, ScalarSubqueryToJoinRule>();

            services.AddSingleton<IRefactoringEngine, SqlRefactoringEngine>();
            services.AddSingleton<ApplicationOrchestrator>();

            services.AddSingleton<XelReader>();
            services.AddSingleton<TemporaryFileManager>();
            services.AddSingleton<Core.Services.AnalysisSessionCoordinator>();
            services.AddSingleton<Core.Services.BrowserLauncher>();
            services.AddSingleton<Core.Services.LogFolderActionService>();
            services.AddSingleton<Core.Services.PdfWordReportService>();
            services.AddSingleton<Core.Services.IPdfWordReportExporter>(sp =>
                sp.GetRequiredService<Core.Services.PdfWordReportService>());
            services.AddSingleton<Core.Services.DocumentOpenService>();
            services.AddSingleton<DeadlockAnalysisService>();
            services.AddSingleton<Core.Services.PlanAnalysisService>();
            services.AddSingleton<Core.Services.DeadlockDocumentController>();
            services.AddSingleton<Core.Services.PlanDocumentController>();
            services.AddSingleton<Core.Services.DocumentRefreshActionService>();
            services.AddSingleton<Core.Services.PlanComparisonController>();
            services.AddSingleton<Core.Services.PlanComparisonTreeService>();
            services.AddSingleton<Core.Services.PlanComparisonTreeViewRenderer>();
            services.AddSingleton<Core.Services.MermaidDiagramService>();
            services.AddSingleton<Core.Services.MermaidDiagramActionService>();
            services.AddSingleton<Core.Services.AnalysisReportController>();
            services.AddSingleton<Core.Services.HtmlReportActionService>();
            services.AddSingleton<Core.Services.PortableReportActionService>();
            services.AddSingleton<Core.Services.TuningSessionService>();
            services.AddSingleton<Core.Services.PlanPropertyService>();
            services.AddSingleton<Core.Services.PlanTreeService>();
            services.AddSingleton<Core.Services.PlanSelectionActionService>();
            services.AddSingleton<Core.Services.PlanOperatorTreeViewRenderer>();
            services.AddSingleton<Core.Services.SqlDiffService>();
            services.AddSingleton<Core.Services.SqlDiffDocumentRenderer>();
            services.AddSingleton<Core.Services.SqlQuickFixService>();
            services.AddSingleton<Core.Services.IFileDialogService, Core.Services.WpfFileDialogService>();
            services.AddSingleton<Core.Services.FileAssociationRegistrationService>();
            services.AddSingleton<Core.Services.IHtmlReportWriter, Core.Services.HtmlReportWriter>();
            services.AddSingleton<Core.Services.HtmlReportExportService>();
            services.AddSingleton<Core.Services.PortableReportExportService>();
            services.AddSingleton<Core.Services.AnalysisClipboardService>();
            services.AddSingleton<Core.Services.MissingIndexDeploymentScriptService>();
            services.AddSingleton<Core.Services.MissingIndexClipboardActionService>();
            services.AddSingleton<Core.Services.DeadlockSelectionDetailService>();
            services.AddSingleton<Core.Services.DeadlockGraphViewportService>();
            services.AddSingleton<Core.Services.DeadlockGraphGeometryService>();
            services.AddSingleton<Core.Services.DeadlockCanvasInteractionService>();
            services.AddSingleton<Core.Services.DeadlockNodeDragService>();
            services.AddSingleton<Core.Services.DeadlockGraphSelectionService>();
            services.AddSingleton<Core.Services.DeadlockGraphLayoutService>();
            services.AddSingleton<Core.Services.DeadlockGraphEdgeService>();
            services.AddSingleton<Core.Services.DeadlockGraphEdgeRegistryService>();
            services.AddSingleton<Core.Services.DeadlockGraphPlacementService>();
            services.AddSingleton<Core.Services.DeadlockPlaybackStateService>();
            services.AddSingleton<Core.Services.DeadlockGraphVisualStateService>();
            services.AddSingleton<Core.Services.DeadlockStepBadgeService>();
            services.AddSingleton<Core.Services.WorkspacePanelLayoutService>();
            services.AddSingleton<Core.Services.TuningSessionActionService>();
            services.AddTransient<MainWindow>();
        }

        protected override void OnExit(ExitEventArgs e)
        {
            Logger.Info("=== SqlXmlAnalyzer WPF 应用退出 ===");
            if (ServiceProvider?.GetService<TemporaryFileManager>() is { } temporaryFileManager)
            {
                temporaryFileManager.Dispose();
            }
            if (ServiceProvider?.GetService<Core.Services.AnalysisSessionCoordinator>() is { } coordinator)
            {
                coordinator.Dispose();
            }
            Logger.Shutdown();
            _crashSession?.Dispose();
            _exceptionHandlers?.Dispose();
            base.OnExit(e);
        }

        private void ShowFriendlyError(string title, Exception ex, string? diagnostic = null)
        {
            // 这里可以弹出友好提示，同时错误已经记录到日志
            string logLocation = Logger.LogFilePath ?? Logger.GetLogDirectory();
            MessageBox.Show(
                $"{title}\n\n日志文件：\n{logLocation}\n\n错误摘要：{diagnostic ?? ex.Message}",
                "SqlXmlAnalyzer 错误",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }

    }
}
