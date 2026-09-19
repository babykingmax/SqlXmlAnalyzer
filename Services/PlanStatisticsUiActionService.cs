using System;
using System.Linq;
using System.Xml.Linq;

namespace SqlXmlAnalyzer.Services
{
    internal sealed class PlanStatisticsUiActionService
    {
        private readonly StatisticsHistogramControl _statisticsHistogramView;

        public PlanStatisticsUiActionService(
            StatisticsHistogramControl statisticsHistogramView)
        {
            _statisticsHistogramView = statisticsHistogramView
                ?? throw new ArgumentNullException(nameof(statisticsHistogramView));
        }

        public void LoadFromPlan(XDocument document, XNamespace showplanNamespace)
        {
            _statisticsHistogramView.ClearSelection();
            var parameterList = document
                .Descendants(showplanNamespace + "ParameterList")
                .Descendants(showplanNamespace + "ColumnReference");
            var sniffedParameter = parameterList.FirstOrDefault(parameter =>
                !string.IsNullOrEmpty(parameter.Attribute("ParameterCompiledValue")?.Value)
                && !string.IsNullOrEmpty(parameter.Attribute("ParameterRuntimeValue")?.Value)
                && parameter.Attribute("ParameterCompiledValue")?.Value
                    != parameter.Attribute("ParameterRuntimeValue")?.Value);

            XElement? displayParameter = sniffedParameter ?? parameterList.FirstOrDefault();
            if (displayParameter != null)
            {
                string column = displayParameter.Attribute("Column")?.Value ?? "@Param";
                string compiled = displayParameter.Attribute("ParameterCompiledValue")?.Value
                    ?? string.Empty;
                string runtime = displayParameter.Attribute("ParameterRuntimeValue")?.Value
                    ?? string.Empty;

                _statisticsHistogramView.LoadParameterData(column, compiled, runtime);
            }

            _statisticsHistogramView.LoadStatisticsUsage(document, showplanNamespace);
        }

        public void LoadFromSelection(Core.Models.PlanDocument model, Core.ViewModels.PlanStatementChoice choice)
        {
            var statement = model.GetStatementSource(choice.Statement.Key);
            var queryPlan = choice.QueryPlan == null ? null : model.GetQueryPlanSource(choice.QueryPlan.Key);
            XNamespace ns = Core.Services.InputRecognitionService.ShowPlanNamespace;
            var context = new XElement(ns + "StatisticsContext");
            if (queryPlan != null) context.Add(new XElement(queryPlan));
            // QueryPlan normally owns ParameterList. A direct statement-level list is
            // also admissible; never import a sibling QueryPlan or nested statement's parameters.
            if (queryPlan?.Descendants(ns + "ParameterList").Any() != true && statement != null)
                foreach (var parameters in statement.Elements(ns + "ParameterList")) context.Add(new XElement(parameters));
            LoadFromPlan(new XDocument(context), ns);
            _statisticsHistogramView.SetSelectionContext($"语句 {choice.Statement.Key.StatementOrdinal}"
                + (choice.QueryPlan == null ? " · 未采集查询计划" : $" · 查询计划 {choice.QueryPlan.Key.QueryPlanOrdinal}"));
        }
    }
}
