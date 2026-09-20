using System.Windows;
using System.Windows.Controls;
using FluentAssertions;
using SqlXmlAnalyzer.Core.Services;
using SqlXmlAnalyzer.Core.ViewModels;
using SqlXmlAnalyzer.Services;

namespace SqlXmlAnalyzer.Tests;

public sealed class StatisticsEvidencePresentationTests
{
    private const string Histogram = "RANGE_HI_KEY\tRANGE_ROWS\tEQ_ROWS\tDISTINCT_RANGE_ROWS\tAVG_RANGE_ROWS\n0\t0\t5\t0\t0\n10\t10\t1\t2\t5";

    [Fact]
    public void LoadingParameters_DoesNotInventADistributionUntilTeachingIsExplicit() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        StatisticsHistogramHardeningTests.EnsureControlResources();
        var control = new StatisticsHistogramControl();
        control.LoadParameterData("@p", "(0)", "(100)");
        Arrange(control);
        control.SourceKind.Should().Be(StatisticsSourceKind.PlanMetadata);
        ((Canvas)control.FindName("DrawCanvas")).Children.Count.Should().Be(0);
        ((TextBlock)control.FindName("TxtCompiledValue")).Text.Should().Be("0");
        ((TextBlock)control.FindName("TxtStatus")).Text.Should().Contain("未载入真实直方图");
        control.SetTeachingMode(true);
        control.SourceKind.Should().Be(StatisticsSourceKind.TeachingExample);
        ((Canvas)control.FindName("DrawCanvas")).Children.Count.Should().BeGreaterThan(0);
        ((TextBlock)control.FindName("TxtParameterSource")).Text.Should().Contain("ParameterList");
        control.SetTeachingMode(false);
        ((Canvas)control.FindName("DrawCanvas")).Children.Count.Should().Be(0);
        return Task.CompletedTask;
    });

    [Fact]
    public void ManualHistogram_RecordsItsOriginAndFailedImportKeepsTheLastValidData() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        StatisticsHistogramHardeningTests.EnsureControlResources();
        var control = new StatisticsHistogramControl();
        control.LoadParameterData("@p", "(0)", "(10)");
        control.SetSelectionContext("语句 2 · 查询计划 1");
        Arrange(control);
        control.TryLoadHistogram(Histogram, out _).Should().BeTrue();
        control.SourceKind.Should().Be(StatisticsSourceKind.ManualHistogram);
        ((TextBlock)control.FindName("TxtStatus")).Text.Should().Contain("手工导入").And.Contain("采集时间未提供").And.Contain("未核验");
        control.TryLoadHistogram("not a histogram", out var error).Should().BeFalse();
        error.Should().NotBeEmpty();
        control.SourceKind.Should().Be(StatisticsSourceKind.ManualHistogram);
        ((TextBlock)control.FindName("TxtImportStatus")).Text.Should().Contain("上次成功导入");
        control.LoadParameterData("@other", "(1)", "");
        control.SourceKind.Should().Be(StatisticsSourceKind.PlanMetadata);
        control.IsTeachingMode.Should().BeFalse();
        ((Canvas)control.FindName("DrawCanvas")).Children.Count.Should().Be(0);
        control.ClearSelection();
        control.SourceKind.Should().Be(StatisticsSourceKind.None);
        return Task.CompletedTask;
    });

    [Fact]
    public void SelectedQueryPlan_UsesOnlyItsParametersAndFallsBackToDirectStatementMetadata() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        StatisticsHistogramHardeningTests.EnsureControlResources();
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap("""
            <StmtSimple><ParameterList><ColumnReference Column="@statement" ParameterCompiledValue="(3)"/></ParameterList>
              <QueryPlan><ParameterList><ColumnReference Column="@first" ParameterCompiledValue="(1)"/></ParameterList><RelOp NodeId="0"/></QueryPlan>
              <QueryPlan><RelOp NodeId="0"/></QueryPlan>
            </StmtSimple>
            """));
        var model = PlanIdentityAdapter.GetDocument(document)!;
        var statement = model.Statements.Single();
        var control = new StatisticsHistogramControl();
        var service = new PlanStatisticsUiActionService(control);
        service.LoadFromSelection(model, new PlanStatementChoice(statement, statement.QueryPlans[0]));
        ((TextBlock)control.FindName("TxtParamName")).Text.Should().Be("@first");
        service.LoadFromSelection(model, new PlanStatementChoice(statement, statement.QueryPlans[1]));
        ((TextBlock)control.FindName("TxtParamName")).Text.Should().Be("@statement");
        ((TextBlock)control.FindName("TxtStatus")).Text.Should().Contain("查询计划 2");
        return Task.CompletedTask;
    });

    private static void Arrange(FrameworkElement control)
    {
        control.Measure(new Size(1000, 720)); control.Arrange(new Rect(0, 0, 1000, 720)); control.UpdateLayout();
    }

    [Fact]
    public void StatisticsPage_OldOrHighlyModifiedStatisticsRemainCluesWithoutCriticalBadge() => PlanGraphAsyncInteractionTests.RunSta(() =>
    {
        StatisticsHistogramHardeningTests.EnsureControlResources();
        var control = new StatisticsHistogramControl();
        var document = SafeXmlHelper.ParseSafe(PlanIdentityModelTests.Wrap("""
            <StmtSimple><QueryPlan><OptimizerStatsUsage>
              <StatisticsInfo Database='[Db]' Schema='[dbo]' Table='[Stable]' Statistics='[IX_Stable]' LastUpdate='2000-01-01' SamplingPercent='100' ModificationCount='0'/>
              <StatisticsInfo Database='[Db]' Schema='[dbo]' Table='[Changed]' Statistics='[IX_Changed]' SamplingPercent='3' ModificationCount='999999'/>
            </OptimizerStatsUsage><RelOp NodeId='0'/></QueryPlan></StmtSimple>
            """));
        control.LoadStatisticsUsage(document, document.Root!.Name.Namespace);
        Arrange(control);
        var displayed = ((DataGrid)control.FindName("GridStatsUsage")).Items.Cast<SqlXmlAnalyzer.Core.Models.StatisticsInfo>().ToArray();
        displayed.Should().HaveCount(2).And.OnlyContain(item => item.Severity == "Info");
        displayed.Should().OnlyContain(item => item.StatusText.Contains("线索"));
        displayed[0].IsStale.Should().BeTrue();
        displayed[1].ModificationCount.Should().Be(999999);
        return Task.CompletedTask;
    });
}
