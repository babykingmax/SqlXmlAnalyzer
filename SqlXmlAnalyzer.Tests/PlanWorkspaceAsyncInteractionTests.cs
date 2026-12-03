using System.Windows.Controls;
using System.Windows;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;
using SqlXmlAnalyzer.Services;
using SqlXmlAnalyzer.Views;
using SqlXmlAnalyzer.Core.Rules;
using static SqlXmlAnalyzer.Tests.Rules.DiagnosticProtocolTests;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanWorkspaceAsyncInteractionTests
{
    [Fact]
    public void Render_PropagatesSessionIdentityAcrossAsyncWorkAndRestoresCaller() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        using var parent = Core.Diagnostics.LogContext.BeginOperation("Caller");
        var parentId = Core.Diagnostics.LogContext.Current.OperationId;
        var (model, view, _, service, sessions) = CreateWorkspace(open: false);
        using (sessions)
        {
            var observed = new List<Guid?>();
            view.NodifyGraph.Nodes.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                    observed.Add(Core.Diagnostics.LogContext.Current.OperationId);
            };
            var input = WorkspaceSelectionTests.Input();
            model.PlanWorkspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
            Core.Diagnostics.LogContext.Current.OperationId.Should().Be(parentId);
            (await service.PendingRender).Should().BeTrue();
            observed.Should().NotBeEmpty().And.OnlyContain(id => id == sessions.Progress.OperationId);
            observed.Should().NotContain(parentId);
            Core.Diagnostics.LogContext.Current.OperationId.Should().Be(parentId);
        }
    });

    [Fact]
    public void InitialRender_KeepsStatementFactsUntilTheUserSelectsANode() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace();
        using (sessions)
        {
            (await service.PendingRender).Should().BeTrue();
            model.PlanWorkspace.DetailsKind.Should().Be(PlanDetailsKind.Statement);
            model.PlanWorkspace.SourceTarget.Should().BeNull();
            view.NodifyGraph.SelectedNode.Should().BeNull();
            view.NodifyGraph.Nodes.Should().NotBeEmpty();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DiagnosticSelectedDuringPreparation_SurvivesTheLatestGraphCommit(bool replaceSelection) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace();
        using (sessions)
        {
            await service.PendingRender;
            var workspace = model.PlanWorkspace;
            workspace.SelectedStatement = workspace.Statements[1];
            var earlier = service.PendingRender;
            if (replaceSelection) workspace.SelectedStatement = workspace.Statements[0];
            service.PendingRender.IsCompleted.Should().BeFalse();
            var issue = workspace.Findings[0];
            workspace.SelectedIssue = issue;
            var evidence = workspace.Evidence.Last();
            workspace.SelectedEvidence = evidence;
            var target = workspace.SourceTarget;

            await Task.WhenAll(earlier, service.PendingRender);

            workspace.SelectedIssue.Should().BeSameAs(issue);
            workspace.SelectedEvidence.Should().BeSameAs(evidence);
            workspace.DetailsKind.Should().Be(PlanDetailsKind.Diagnostic);
            workspace.SourceTarget.Should().BeSameAs(target);
            view.NodifyGraph.SelectedNode!.Identity.Should().Be(target!.Location.Operator);
            view.RecostDataGrid.SelectedItem.Should().BeSameAs(view.NodifyGraph.SelectedNode);
            view.PropertiesGrid.ItemsSource.Should().NotBeNull();
        }
    });

    [Fact]
    public void DocumentEvidenceAcrossBatches_PreservesDiagnosticContextThroughAsyncRendering() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace(open: false);
        using (sessions)
        {
            var input = WorkspaceSelectionTests.Input("imp10_scoped_identities.sqlplan");
            var engine = new RuleEngine();
            engine.RegisterRule(new NativeRule("TEST_DOCUMENT", context => RuleEvaluation.Hit(
                new DiagnosticProposal("DOC", "全局证据", "跨语句", Core.Abstractions.IssueSeverity.Warning)
                {
                    SemanticCode = "DOC", Title = "全局证据", Summary = "跨语句", Scope = RuleScope.Plan,
                    Evidence = context.Analysis.Model.Operators.Select(op =>
                        new DiagnosticEvidence("node", op.Key.NodeId, "RelOp", op.Location)).ToArray()
                }), RuleScope.Plan));
            var workspace = model.PlanWorkspace;
            workspace.Open(input.Document!, engine.AnalyzePlanDetailed(input.Document!, WorkspaceSelectionTests.Ns), [], input);
            await service.PendingRender;
            var issue = workspace.Findings.Single();
            workspace.SelectedIssue = issue;
            var evidence = workspace.Evidence.Last();
            workspace.SelectedEvidence = evidence;

            (await service.WaitForPendingRenderAsync()).Should().BeTrue();

            workspace.SelectedIssue.Should().BeSameAs(issue);
            workspace.SelectedEvidence.Should().BeSameAs(evidence);
            workspace.DetailsKind.Should().Be(PlanDetailsKind.Diagnostic);
            workspace.Evidence.Should().HaveCount(6);
            workspace.SelectedBatch!.Key.Should().Be(evidence.Location.Batch);
            workspace.SelectedStatement!.QueryPlan!.Key.Should().Be(evidence.Location.QueryPlan);
            workspace.SourceTarget!.Location.Should().Be(evidence.Location);
            view.NodifyGraph.SelectedNode!.Identity.Should().Be(evidence.Location.Operator);
        }
    });

    [Fact]
    public void GraphSelection_UpdatesFactsThroughWorkspaceServiceWithoutMovingTheViewport() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace();
        using (sessions)
        {
            (await service.PendingRender).Should().BeTrue();
            var graph = view.NodifyGraph;
            graph.Measure(new Size(900, 600)); graph.Arrange(new Rect(0, 0, 900, 600)); graph.UpdateLayout();
            await graph.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);
            var node = graph.Nodes.First();
            graph.SelectedNode = null;
            var editor = (Nodify.NodifyEditor)graph.FindName("Editor");
            editor.ViewportLocation = new Point(1200, 800);
            var location = editor.ViewportLocation;
            double zoom = editor.ViewportZoom;

            // SelectedNode is also the target of Nodify's mouse selection binding;
            // this raises NodeSelected -> GraphNodeSelected -> the production UI service.
            graph.SelectedNode = node;
            await graph.Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ContextIdle);

            model.PlanWorkspace.DetailsKind.Should().Be(PlanDetailsKind.Operator);
            model.PlanWorkspace.SourceTarget!.Location.Operator.Should().Be(node.Identity);
            model.PlanWorkspace.SelectedIssue.Should().BeNull();
            view.RecostDataGrid.SelectedItem.Should().BeSameAs(node);
            view.PropertiesGrid.ItemsSource.Should().NotBeNull();
            editor.ViewportLocation.Should().Be(location);
            editor.ViewportZoom.Should().Be(zoom);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UserInputDuringCardCommit_RemainsEffectiveAfterInitialization(bool changeStatement) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace(open: false);
        using (sessions)
        {
            var workspace = model.PlanWorkspace;
            var graph = view.NodifyGraph;
            Task? userInput = null;
            PlanNodeViewModel? selected = null;
            graph.PropertyChanged += (_, args) =>
            {
                if (args.PropertyName != nameof(PlanGraphControl.AllNodes) || graph.AllNodes.Count == 0 || userInput != null) return;
                // Queue input after the synchronous initialization guard is released,
                // ahead of Background-priority card batches; no sleeps or timing races.
                userInput = graph.Dispatcher.InvokeAsync(() =>
                {
                    service.PendingRender.IsCompleted.Should().BeFalse();
                    if (changeStatement) workspace.SelectedStatement = workspace.Statements[1];
                    else
                    {
                        selected = graph.AllNodes[0];
                        graph.SelectedNode = null;
                        graph.SelectedNode = selected;
                    }
                }, System.Windows.Threading.DispatcherPriority.Send).Task;
            };
            var input = WorkspaceSelectionTests.Input();
            workspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
            var initialRender = service.PendingRender;
            await initialRender;
            userInput.Should().NotBeNull();
            await userInput!;
            (await service.WaitForPendingRenderAsync()).Should().BeTrue();

            if (changeStatement)
            {
                workspace.SelectedStatement.Should().BeSameAs(workspace.Statements[1]);
                workspace.DetailsKind.Should().Be(PlanDetailsKind.Statement);
                graph.SelectedNode.Should().BeNull();
                graph.AllNodes.Select(node => node.RawElement).Should().Equal(workspace.Selection!.Operators);
            }
            else
            {
                workspace.DetailsKind.Should().Be(PlanDetailsKind.Operator);
                workspace.SourceTarget!.Location.Operator.Should().Be(selected!.Identity);
                graph.SelectedNode.Should().BeSameAs(selected);
            }
        }
    });

    [Fact]
    public void CompletedPlan_WhenDeadlockLoadBegins_RemainsNavigable() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace(open: false);
        using (sessions)
        {
            string operators = string.Concat(Enumerable.Range(1, 129)
                .Select(id => $"<RelOp NodeId='{id}' PhysicalOp='Constant Scan' EstimateRows='1'/>"));
            var input = new InputRecognitionService().Parse(PlanIdentityModelTests.Wrap(
                $"<StmtSimple StatementText='SELECT 1'><QueryPlan><RelOp NodeId='0' PhysicalOp='Concatenation' EstimateRows='1'><Concat>{operators}</Concat></RelOp></QueryPlan></StmtSimple>"));
            model.PlanWorkspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
            (await service.PendingRender).Should().BeTrue();
            var retainedNodes = view.NodifyGraph.AllNodes.ToArray();

            sessions.Begin(AnalysisDocumentKind.DeadlockXml);
            await view.NodifyGraph.NavigatePageAsync(64);

            view.NodifyGraph.Nodes.Should().ContainSingle().Which.Should().BeSameAs(retainedNodes[64],
                "page navigation opens the selected connected branch, which is a leaf in this fixture");
            view.NodifyGraph.PendingPage.IsCompletedSuccessfully.Should().BeTrue();
            model.PlanWorkspace.Document.Should().BeSameAs(input.Document);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ClearResults_RemovesSqlAndStatisticsDuringCompletedOrPendingRender(bool pending) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, diff, service, sessions) = CreateWorkspace();
        using (sessions)
        {
            (await service.PendingRender).Should().BeTrue();
            diff.SetSql("SELECT 'previous original'", "SELECT 'previous candidate'", null);
            model.CurrentRewriteSource = "previous source";
            XNamespace ns = InputRecognitionService.ShowPlanNamespace;
            var statistics = new XDocument(new XElement(ns + "QueryPlan",
                new XElement(ns + "ParameterList", new XElement(ns + "ColumnReference",
                    new XAttribute("Column", "@previous"), new XAttribute("ParameterCompiledValue", "1"), new XAttribute("ParameterRuntimeValue", "20"))),
                new XElement(ns + "OptimizerStatsUsage", new XElement(ns + "StatisticsInfo",
                    new XAttribute("Database", "[previous_db]"), new XAttribute("Schema", "[dbo]"),
                    new XAttribute("Table", "[previous_table]"), new XAttribute("Statistics", "[previous_stats]")))));
            new PlanStatisticsUiActionService(view.StatisticsHistogram).LoadFromPlan(statistics, ns);
            var statsInput = (TextBox)view.StatisticsHistogram.FindName("TxtStatsInput");
            statsInput.Text.Should().Contain("previous_table");
            Task render = Task.CompletedTask;
            if (pending)
            {
                model.PlanWorkspace.SelectedStatement = model.PlanWorkspace.Statements[1];
                render = service.PendingRender;
            }

            model.ClearResults();
            await render;
            await service.PendingRender;

            diff.CurrentOriginalSql.Should().BeEmpty();
            diff.CurrentRefactoredSql.Should().BeEmpty();
            model.CurrentRewriteSource.Should().BeEmpty();
            model.CurrentRewriteReview.Should().BeNull();
            model.PlanStatementText.Should().BeEmpty();
            model.PlanWarningsText.Should().BeEmpty();
            view.NodifyGraph.AllNodes.Should().BeEmpty();
            ((TextBlock)view.StatisticsHistogram.FindName("TxtParamName")).Text.Should().NotContain("previous");
            ((DataGrid)view.StatisticsHistogram.FindName("GridStatsUsage")).Items.Count.Should().Be(0);
            ((Canvas)view.StatisticsHistogram.FindName("DrawCanvas")).Children.Count.Should().Be(0);
            statsInput.Text.Should().NotContain("previous");
        }
    });

    [Fact]
    public void DocumentCommit_WhenPresentationFails_DoesNotTreatClearedSelectionAsSuccess() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace(open: false);
        using (sessions)
        {
            var request = sessions.Begin();
            sessions.Report(request.RequestId, AnalysisOperationState.PreparingView);
            using var scope = service.BeginDocumentRender(request.RequestId);
            view.NodifyGraph.Nodes.CollectionChanged += (_, e) =>
            {
                if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add)
                    throw new System.IO.InvalidDataException("Synthetic invalid presentation input.");
            };
            var input = WorkspaceSelectionTests.Input();
            model.PlanWorkspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
            (await service.WaitForPendingRenderAsync()).Should().BeFalse();
            sessions.Progress.State.Should().Be(AnalysisOperationState.Failed);
            view.NodifyGraph.AllNodes.Should().BeEmpty();
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DocumentCommit_WhenSelectionIsReplaced_WaitsForLatestWithoutStealingCompletion(bool cancel) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace(open: false);
        using (sessions)
        {
            var request = sessions.Begin();
            sessions.Report(request.RequestId, AnalysisOperationState.PreparingView);
            using var scope = service.BeginDocumentRender(request.RequestId);
            var input = WorkspaceSelectionTests.Input();
            model.PlanWorkspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
            var waiting = service.WaitForPendingRenderAsync();
            model.PlanWorkspace.SelectedStatement = model.PlanWorkspace.Statements[1];
            if (cancel) sessions.CancelCurrent();
            (await waiting).Should().Be(!cancel);
            sessions.Progress.RequestId.Should().Be(request.RequestId);
            if (cancel)
            {
                sessions.Progress.State.Should().Be(AnalysisOperationState.Cancelled);
                view.NodifyGraph.AllNodes.Should().BeEmpty();
            }
            else
            {
                view.NodifyGraph.AllNodes.Select(n => n.RawElement).Should().Equal(model.PlanWorkspace.Selection!.Operators);
                sessions.Progress.State.Should().Be(AnalysisOperationState.PreparingView, "the document caller still has to commit SQL comparison and statistics");
                sessions.Report(request.RequestId, AnalysisOperationState.Ready).Should().BeTrue();
            }
        }
    });

    [Fact]
    public void DocumentScope_WhenOlderRequestFinishes_DoesNotReleaseTheNewOwner() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, _, _, service, sessions) = CreateWorkspace(open: false);
        using (sessions)
        {
            var old = service.BeginDocumentRender(sessions.Begin().RequestId);
            var latest = sessions.Begin();
            using var current = service.BeginDocumentRender(latest.RequestId);
            old.Dispose();
            sessions.Report(latest.RequestId, AnalysisOperationState.PreparingView);
            var input = WorkspaceSelectionTests.Input();
            model.PlanWorkspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
            (await service.WaitForPendingRenderAsync()).Should().BeTrue();
            sessions.Progress.RequestId.Should().Be(latest.RequestId);
            sessions.Progress.State.Should().Be(AnalysisOperationState.PreparingView);
        }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Selection_WhenReplacedDuringPreparation_CompletesLatestSelection(bool partial) => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, diff, service, sessions) = CreateWorkspace();
        using (sessions)
        {
            await service.PendingRender;
            if (partial)
            {
                var operation = sessions.Begin();
                sessions.Report(operation.RequestId, AnalysisOperationState.Partial);
            }
            model.PlanWorkspace.SelectedStatement = model.PlanWorkspace.Statements[1];
            var old = service.PendingRender;
            model.PlanWorkspace.SelectedStatement = model.PlanWorkspace.Statements[0];
            await Task.WhenAll(old, service.PendingRender);
            sessions.Progress.State.Should().Be(partial ? AnalysisOperationState.Partial : AnalysisOperationState.Ready);
            diff.CurrentOriginalSql.Should().Be(model.PlanWorkspace.SelectedStatement!.Statement.Text);
            view.NodifyGraph.AllNodes.Select(n => n.RawElement).Should().Equal(model.PlanWorkspace.Selection!.Operators);
        }
    });

    [Fact]
    public void Selection_WhenCancelledAfterReplacement_RemovesIncompleteView() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var (model, view, _, service, sessions) = CreateWorkspace();
        using (sessions)
        {
            await service.PendingRender;
            model.PlanWorkspace.SelectedStatement = model.PlanWorkspace.Statements[1];
            model.PlanWorkspace.SelectedStatement = model.PlanWorkspace.Statements[0];
            sessions.CancelCurrent();
            (await service.PendingRender).Should().BeFalse();
            sessions.Progress.State.Should().Be(AnalysisOperationState.Cancelled);
            view.NodifyGraph.AllNodes.Should().BeEmpty();
        }
    });

    private static (MainViewModel Model, PlanWorkspaceView View, SqlDiffUiActionService Diff,
        PlanWorkspaceUiActionService Service, AnalysisSessionCoordinator Sessions) CreateWorkspace(bool open = true)
    {
        // These tests exercise control state without materializing a window.
        // Full theme/template validation runs in the separate WPF probe process.
        if (System.Windows.Application.Current == null)
        {
            var application = new System.Windows.Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            foreach (var key in new[] { "MaterialDesignFlatButton", "MaterialDesignRaisedButton", "MaterialDesignOutlinedButton", "SecondaryButtonStyle" })
            {
                var style = new Style(typeof(Button));
                style.Seal();
                application.Resources[key] = style;
            }
        }
        var model = new MainViewModel();
        var view = new PlanWorkspaceView { DataContext = model };
        var diff = new SqlDiffUiActionService(new(), new(new()), new RichTextBox(), new RichTextBox(), view.StatementTextBox);
        var sessions = new AnalysisSessionCoordinator();
        var service = new PlanWorkspaceUiActionService(model, view, diff, new(view.StatisticsHistogram), sessions: sessions);
        if (open)
        {
            var input = WorkspaceSelectionTests.Input();
            model.PlanWorkspace.Open(input.Document!, WorkspaceSelectionTests.Report(input.Document!), [], input);
        }
        return (model, view, diff, service, sessions);
    }
}
