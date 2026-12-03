using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using FluentAssertions;
using SqlXmlAnalyzer.Application.Collection;
using SqlXmlAnalyzer.ViewModels;
using SqlXmlAnalyzer.Views;

namespace SqlXmlAnalyzer.Tests.Collection;

public class CollectionUiTests
{
    [Fact] public void Window_OfflineHistorySelectsPlanAndRoutesABActions() => PlanGraphAsyncInteractionTests.RunSta(async () =>
    {
        var capture = await new SqlServerEvidenceCollector(new EvidenceCollectorTests.FakeSession())
            .CollectAsync(EvidenceCollectorTests.Connection, EvidenceCollectorTests.Request, default);
        var plan = new CapturedPlan("QS/10/1", 10, 1, "QueryStoreCompiledPlan", DateTimeOffset.UtcNow,
            "<ShowPlanXML xmlns='http://schemas.microsoft.com/sqlserver/2004/07/showplan'/>", "SELECT 1");
        var model = new DatabaseEvidenceViewModel();
        model.Publish(capture with { Plans = [plan], History = QueryHistoryAggregation.Aggregate([QueryHistoryAggregationTests.Row()]) });
        var routed = new List<string>();
        var window = new DatabaseEvidenceWindow(model, (p, target) => { p.Should().BeSameAs(plan); routed.Add(target); return Task.CompletedTask; })
        { Left = -20000, Top = 0, ShowInTaskbar = false, WindowStartupLocation = WindowStartupLocation.Manual };
        try
        {
            window.Show(); window.UpdateLayout();
            model.SelectedHistory = model.History[0]; model.SelectedPlan.Should().BeSameAs(plan);
            var tabs = Descendants<TabControl>(window).First(); tabs.SelectedIndex = 2; window.UpdateLayout();
            foreach (string label in new[] { "打开选中计划", "设为 A", "设为 B" })
                Descendants<Button>(window).Single(b => Equals(b.Content, label)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            routed.Should().Equal("Open", "A", "B");
            model.IsBusy.Should().BeFalse();
        }
        finally { window.Close(); }
    });

    [Fact] public async Task ViewModel_DefaultWindowIsWithinBudgetAndConcurrentCollectIsRejected()
    {
        var collector = new BlockingCollector();
        var model = new DatabaseEvidenceViewModel(collector);
        var first = model.CollectAsync("secret");
        await collector.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await model.CollectAsync("second");
        collector.Calls.Should().Be(1);
        model.IsBusy.Should().BeTrue(); model.Cancel();
        await first.WaitAsync(TimeSpan.FromSeconds(5)); model.IsBusy.Should().BeFalse();
    }
    private sealed class BlockingCollector : ISqlServerEvidenceCollector
    {
        public int Calls;
        public TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<EvidenceCapture> CollectAsync(EvidenceConnection connection, CollectionRequest request, CancellationToken cancellationToken)
        {
            Calls++; request.Validate(); Entered.SetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException();
        }
    }
    internal static IEnumerable<T> Descendants<T>(DependencyObject node) where T : DependencyObject
    {
        for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
        {
            var child = VisualTreeHelper.GetChild(node, i);
            if (child is T typed) yield return typed;
            foreach (var item in Descendants<T>(child)) yield return item;
        }
    }
}
