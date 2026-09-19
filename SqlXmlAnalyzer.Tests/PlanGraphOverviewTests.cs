using FluentAssertions;
using SqlXmlAnalyzer.Core.Models;
using SqlXmlAnalyzer.Core.Services;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SqlXmlAnalyzer.Tests;

public sealed class PlanGraphOverviewTests
{
    private static readonly PlanQueryPlanKey Plan = new(new(new("overview", 0), 0), 0);
    private static PlanOperatorKey Key(int value) => new(Plan, value.ToString(), value);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OverlappingSixDipHitTargets_ZoomWithoutGuessingAnOperator(bool doubleClick) => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var overview = Create(0.01);
        var point = new Point(100, 50);
        overview.Selection = Key(0);
        int selections = 0, opened = 0;
        overview.OperatorSelected += (_, _) => selections++;
        overview.OperatorOpened += (_, _) => opened++;
        overview.HitCandidates(point).Should().HaveCount(2);
        double before = overview.Viewport.Zoom;
        overview.ActivatePoint(point, doubleClick);
        overview.Viewport.Zoom.Should().BeApproximately(before * 1.2, 0.000001);
        overview.Selection.Should().Be(Key(0));
        selections.Should().Be(0);
        opened.Should().Be(0);
        return Task.CompletedTask;
    });

    [Fact]
    public void UniqueHit_SelectsTheExactIdentityAndDoubleClickOpensDetails() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        var overview = Create(1);
        PlanOperatorKey? selected = null, opened = null;
        overview.OperatorSelected += (_, key) => selected = key;
        overview.OperatorOpened += (_, key) => opened = key;
        var point = new Point(100, 50);
        overview.HitCandidates(point).Should().Equal(Key(0));
        overview.ActivatePoint(point, true);
        selected.Should().Be(Key(0));
        opened.Should().Be(Key(0));
        overview.Viewport.Zoom.Should().Be(1);
        return Task.CompletedTask;
    });

    private static PlanGraphOverview Create(double zoom)
    {
        var overview = new PlanGraphOverview
        {
            Snapshot = new PlanGraphSnapshot(new[]
            {
                new PlanGraphSnapshotNode(Key(0), null, "Root", "", 0, 0),
                new PlanGraphSnapshotNode(Key(1), Key(0), "Input", "", 0, 100)
            })
        };
        overview.Measure(new Size(200, 100));
        overview.Arrange(new Rect(0, 0, 200, 100));
        overview.SetViewport(new(zoom, 130, 44));
        // SetViewport invalidates the retained drawing. Commit that layout/render
        // work before exercising the exact hit rectangles produced by OnRender.
        overview.UpdateLayout();
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        var bitmap = new RenderTargetBitmap(200, 100, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(overview);
        return overview;
    }
}
