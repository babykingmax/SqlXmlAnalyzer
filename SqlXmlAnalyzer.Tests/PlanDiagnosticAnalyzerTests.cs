using System.Linq;
using System.Xml.Linq;
using FluentAssertions;
using SqlXmlAnalyzer.Core;
using SqlXmlAnalyzer.Core.Rules;
using SqlXmlAnalyzer.Tests.Utilities;
using Xunit;

namespace SqlXmlAnalyzer.Tests
{
    public class PlanDiagnosticAnalyzerTests
    {
        private readonly RuleEngine _ruleEngine;
        private readonly XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        public PlanDiagnosticAnalyzerTests()
        {
            _ruleEngine = new RuleEngine();
            _ruleEngine.RegisterDefaultRules();
        }

        [Fact]
        public void DetectImplicitConversion_ShouldReturnWarning()
        {
            // Arrange
            string xmlContent = EmbeddedResourceHelper.GetResourceContent("plan_implicit_conversion.sqlplan");
            var doc = XDocument.Parse(xmlContent);
            var rootRelOp = doc.Descendants(ns + "RelOp").First();

            // Act
            var results = _ruleEngine.AnalyzeNode(rootRelOp, ns);
            var convResult = results.FirstOrDefault(r => r.RuleId == "RULE_001_IMPLICIT_CONV");

            // Assert
            convResult.Should().NotBeNull();
            convResult!.Message.Should().Contain("CONVERT_IMPLICIT");
            convResult.Severity.Should().Be("Critical"); // It's an Index Scan, so should be Critical
        }

        [Fact]
        public void DetectMissingIndex_ShouldReturnSuggestion()
        {
            // Arrange
            string xmlContent = EmbeddedResourceHelper.GetResourceContent("plan_missing_index.sqlplan");
            var doc = XDocument.Parse(xmlContent);

            // Act
            // Test text report
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            // Test object extraction
            var suggestions = PlanDiagnosticAnalyzer.ExtractMissingIndexes(doc, ns);

            // Assert Text Report
            report.Should().Contain("RULE_020_MISSING_INDEX").And.Contain("兼容说明");
            report.Should().Contain("[dbo].[Orders]");
            report.Should().Contain("CREATE NONCLUSTERED INDEX");

            // Assert Object Extraction
            suggestions.Should().NotBeEmpty();
            var mi = suggestions.First();
            mi.Table.Should().Be("[Orders]");
            mi.Schema.Should().Be("[dbo]");
            mi.KeyColumns.Should().NotBeEmpty();
            // The fixture declares a missing index but captures no predicate/output columns.
            // Optimizer Impact is retained separately; missing scoring evidence is not free points.
            mi.Score.Should().Be(0);
            mi.ScoreAssessment!.KnownOutputCoverage.Should().BeNull();
            mi.ScoreAssessment.EvidenceSource.Should().Be("MISSING_PREDICATE_EVIDENCE");
            mi.CapturedImpact.Should().Be(89);
            mi.CreateIndexStatement.Should().Contain("CREATE NONCLUSTERED INDEX");
        }

        [Fact]
        public void DetectNoWarnings_OnCleanPlan_ReturnsEmpty()
        {
            // Arrange
            string xmlContent = EmbeddedResourceHelper.GetResourceContent("plan_clean.sqlplan");
            var doc = XDocument.Parse(xmlContent);
            var rootRelOp = doc.Descendants(ns + "RelOp").First();

            // Act
            var ruleResults = _ruleEngine.AnalyzeNode(rootRelOp, ns);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            // Assert
            ruleResults.Should().BeEmpty();
            report.Should().NotContain("CONVERT_IMPLICIT");
            PlanDiagnosticAnalyzer.AnalyzeDetailed(doc, ns).Diagnostics.Should().NotContain(d => d.RuleId == "RULE_020_MISSING_INDEX");
        }

        [Fact]
        public void DetectKeyLookup_ShouldReturnWarning()
        {
            // Arrange
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <RelOp NodeId=""0"" PhysicalOp=""Key Lookup"" LogicalOp=""Key Lookup"">
                                      <IndexScan>
                                        <Object Database=""[TestDB]"" Schema=""[dbo]"" Table=""[Users]"" Index=""[PK_Users]"" />
                                      </IndexScan>
                                    </RelOp>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            var rootRelOp = doc.Descendants(ns + "RelOp").First();

            // Act
            var results = _ruleEngine.AnalyzeNode(rootRelOp, ns);
            var keyLookupResult = results.FirstOrDefault(r => r.RuleId == "RULE_002_KEY_LOOKUP");

            // Assert
            keyLookupResult.Should().NotBeNull();
            keyLookupResult!.Message.Should().Contain("Key Lookup");
            keyLookupResult.Message.Should().Contain("[Users].[PK_Users]");
            keyLookupResult.Severity.Should().Be("Warning");
        }

        [Fact]
        public void DetectParameterSniffing_ShouldReturnWarning()
        {
            // Arrange
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <BatchSequence><Batch><Statements><StmtSimple StatementText=""SELECT @p1"">
                                    <QueryPlan>
                                      <ParameterList>
                                        <ColumnReference Column=""@p1"" ParameterCompiledValue=""(1)"" ParameterRuntimeValue=""(2)"" />
                                      </ParameterList>
                                      <RelOp NodeId=""0"" PhysicalOp=""Nested Loops"" />
                                    </QueryPlan>
                                    </StmtSimple></Statements></Batch></BatchSequence>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            var rootRelOp = doc.Descendants(ns + "RelOp").First();

            // Act
            var results = _ruleEngine.AnalyzeNode(rootRelOp, ns);
            var paramResult = results.FirstOrDefault(r => r.RuleId == "RULE_003_PARAM_SNIFFING");

            // Assert
            paramResult.Should().NotBeNull();
            paramResult!.Message.Should().Contain("@p1");
            paramResult.Message.Should().Contain("编译值: (1)");
            paramResult.Message.Should().Contain("运行值: (2)");
            paramResult.Location!.QueryPlan.Should().NotBeNull();
            paramResult.Message.Should().Contain("N/A（缺少可比指标）");
            // Different parameter values without comparable runtime rows are informational.
            paramResult.Severity.Should().Be("Info");
        }

        [Fact]
        public void GenerateDiagnosticReport_WithMemoryGrant_ShouldReturnWarning()
        {
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <BatchSequence><Batch><Statements><StmtSimple>
                                    <QueryPlan>
                                        <MemoryGrantInfo GrantedMemory=""20480"" MaxUsedMemory=""1024"" />
                                        <RelOp NodeId=""0"" PhysicalOp=""Table Scan"">
                                           <TableScan><Object Database=""[DB]"" Schema=""[dbo]"" Table=""[T1]"" /></TableScan>
                                        </RelOp>
                                    </QueryPlan>
                                    </StmtSimple></Statements></Batch></BatchSequence>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            report.Should().Contain("内存预估过度");
            // report.Should().Contain("Table Scan"); // No EstimateRows so RelOp diagnostic skipped
        }

        [Fact]
        public void GenerateDiagnosticReport_WithImplicitConversion_ShouldReturnWarning()
        {
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <BatchSequence><Batch><Statements><StmtSimple>
                                    <QueryPlan>
                                        <PlanAffectingConvert Expression=""CONVERT_IMPLICIT(INT, [X])"" />
                                        <RelOp NodeId=""0"" PhysicalOp=""Compute Scalar"">
                                            <ComputeScalar>
                                                <ScalarOperator ScalarString=""CONVERT_IMPLICIT(VARCHAR, [Y])"" />
                                            </ComputeScalar>
                                        </RelOp>
                                    </QueryPlan>
                                    </StmtSimple></Statements></Batch></BatchSequence>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            report.Should().Contain("隐式转换风险");
            report.Should().Contain("CONVERT_IMPLICIT(INT, [X])");
            report.Should().Contain("CONVERT_IMPLICIT(VARCHAR, [Y])");
        }

        [Fact]
        public void GenerateDiagnosticReport_WithSpoolAndSort_ShouldReturnWarning()
        {
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <BatchSequence><Batch><Statements><StmtSimple>
                                    <QueryPlan>
                                        <RelOp NodeId=""0"" PhysicalOp=""Table Spool"" EstimateRows=""100"" EstimatedTotalSubtreeCost=""50""></RelOp>
                                        <RelOp NodeId=""1"" PhysicalOp=""Sort"" EstimateRows=""100"" EstimatedTotalSubtreeCost=""10""></RelOp>
                                    </QueryPlan>
                                    </StmtSimple></Statements></Batch></BatchSequence>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            report.Should().Contain("Spool");
            report.Should().Contain("Sort");
        }

        [Fact]
        public void GenerateDiagnosticReport_WithCardinalityEstimationError_ShouldReturnWarning()
        {
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <BatchSequence><Batch><Statements><StmtSimple>
                                    <QueryPlan>
                                        <!-- UDF Bomb -->
                                        <RelOp NodeId=""7"" PhysicalOp=""Table Valued Function"" LogicalOp=""Table Valued Function"" EstimateRows=""10"">
                                            <RunTimeInformation>
                                                <RunTimeCountersPerThread Thread=""0"" ActualRows=""2000"" ActualExecutions=""1"" />
                                            </RunTimeInformation>
                                        </RelOp>
                                        
                                        <!-- Card error with AND -->
                                        <RelOp NodeId=""8"" PhysicalOp=""Table Scan"" EstimateRows=""1"">
                                            <Predicate><ScalarOperator ScalarString=""[A] = 1 AND [B] = 2"" /></Predicate>
                                            <RunTimeInformation><RunTimeCountersPerThread Thread=""0"" ActualRows=""2000"" ActualExecutions=""1"" /></RunTimeInformation>
                                        </RelOp>

                                        <!-- Key Lookup -->
                                        <RelOp NodeId=""9"" PhysicalOp=""Key Lookup"">
                                            <IndexScan>
                                                <Object Database=""[A]"" Schema=""[dbo]"" Table=""[T]"" />
                                            </IndexScan>
                                        </RelOp>
                                        
                                        <!-- Card error with Function -->
                                        <RelOp NodeId=""10"" PhysicalOp=""Table Scan"" EstimateRows=""1"">
                                            <Predicate><ScalarOperator ScalarString=""UPPER([A]) = 'A'"" /></Predicate>
                                            <RunTimeInformation><RunTimeCountersPerThread Thread=""0"" ActualRows=""2000"" ActualExecutions=""1"" /></RunTimeInformation>
                                        </RelOp>
                                        
                                        <!-- Index Seek without RunTimeInformation -->
                                        <RelOp NodeId=""11"" PhysicalOp=""Index Seek"">
                                            <IndexSeek>
                                                <SeekPredicates><SeekPredicateNew><ScalarOperator ScalarString=""[Id]=1""/></SeekPredicateNew></SeekPredicates>
                                            </IndexSeek>
                                            <Predicate><ScalarOperator ScalarString=""[B]=2""/></Predicate>
                                        </RelOp>
                                    </QueryPlan>
                                    </StmtSimple></Statements></Batch></BatchSequence>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            report.Should().Contain("RowsPerExecution").And.Contain("现有证据不能确定根因");
        }



        [Fact]
        public void GenerateDiagnosticReport_QueryPlanWaitsMeetingBothThresholds_ReturnWarnings()
        {
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <BatchSequence><Batch><Statements>
                                    <StmtSimple StatementOptmEarlyAbortReason=""TimeOut"" StatementOptmLevel=""FULL"" StatementSubTreeCost=""60.5"">
                                    <QueryPlan CompileTime=""600"" CompileCPU=""550"">
                                        <WaitStats>
                                            <Wait WaitType=""CXPACKET"" WaitTimeMs=""2000"" WaitCount=""20"" />
                                            <Wait WaitType=""RESOURCE_SEMAPHORE"" WaitTimeMs=""1200"" WaitCount=""10"" />
                                        </WaitStats>
                                        <QueryTimeStats CpuTime=""40"" ElapsedTime=""100"" />
                                    </QueryPlan>
                                    </StmtSimple>
                                    </Statements></Batch></BatchSequence>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            report.Should().Contain("查询等待事实");
            report.Should().Contain("CXPACKET");
            report.Should().Contain("内存准入等待事实");
            var waits = PlanDiagnosticAnalyzer.AnalyzeDetailed(doc, ns).Diagnostics
                .Where(d => d.RuleId is "RULE_036_WAIT_STATS" or "RULE_037_RESOURCE_SEMAPHORE").ToArray();
            waits.Should().HaveCount(2).And.OnlyContain(d => d.Severity == SqlXmlAnalyzer.Core.Abstractions.IssueSeverity.Warning);
            waits.Should().OnlyContain(d => d.Scope == RuleScope.QueryPlan && d.Location.QueryPlan != null
                && d.Location.Operator == null && d.NodeId == null);
            waits.Should().OnlyContain(d => d.Evidence.Any(e => e.Name == "WaitCount" && e.Value != null));
            report.Should().Contain("SQL 优化器因 [TimeOut] 提前中止");
            report.Should().Contain("编译开销较高").And.Contain("编译时间 600 毫秒 (CPU: 550 毫秒)")
                .And.Contain("不能据此认定本次执行缓存未命中或发生重编译");
            report.Should().Contain("复杂计划编译");
        }

        [Fact]
        public void GenerateDiagnosticReport_DocumentWaitStats_DoNotBindToTheFirstOperator()
        {
            var doc = XDocument.Parse($"""
                <ShowPlanXML xmlns="{ns}">
                  <WaitStats>
                    <Wait WaitType="CXPACKET" WaitTimeMs="20000" WaitCount="200" />
                    <Wait WaitType="RESOURCE_SEMAPHORE" WaitTimeMs="12000" WaitCount="100" />
                  </WaitStats>
                  <BatchSequence><Batch><Statements>
                    <StmtSimple StatementText="SELECT 1"><QueryPlan><RelOp NodeId="0" PhysicalOp="Constant Scan" /></QueryPlan></StmtSimple>
                    <StmtSimple StatementText="SELECT 2"><QueryPlan><RelOp NodeId="0" PhysicalOp="Constant Scan" /></QueryPlan></StmtSimple>
                  </Statements></Batch></BatchSequence>
                </ShowPlanXML>
                """);
            var diagnostics = PlanDiagnosticAnalyzer.AnalyzeDetailed(doc, ns);
            diagnostics.Diagnostics.Should().NotContain(d => d.RuleId == "RULE_036_WAIT_STATS" || d.RuleId == "RULE_037_RESOURCE_SEMAPHORE");
            diagnostics.Runs.Where(r => r.RuleId is "RULE_036_WAIT_STATS" or "RULE_037_RESOURCE_SEMAPHORE")
                .Should().HaveCount(4).And.OnlyContain(r => r.Status == RuleRunStatus.Skipped
                    && r.ReasonCode == "RULE_MISSING_EVIDENCE" && r.Location.QueryPlan != null && r.Location.Operator == null);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);
            report.Should().NotContain("查询等待事实").And.NotContain("内存准入等待事实");
        }
        [Fact]
        public void GenerateDiagnosticReport_WithAdvancedDiagnostics_ShouldReturnWarnings()
        {
            string xmlContent = @"<ShowPlanXML xmlns=""http://schemas.microsoft.com/sqlserver/2004/07/showplan"">
                                    <BatchSequence><Batch><Statements><StmtSimple StatementText=""SELECT (SELECT 1), (SELECT 2) FROM T"">
                                    <QueryPlan>
                                        <ParameterList>
                                            <ColumnReference Column=""@p1"" ParameterCompiledValue=""1"" ParameterRuntimeValue=""1000"" />
                                        </ParameterList>
                                        <ScalarOperator ScalarString=""subquery"" />
                                        <ScalarOperator ScalarString=""subquery"" />
                                        <ScalarOperator ScalarString=""subquery"" />
                                        <!-- Nested Loops Inequality -->
                                        <RelOp NodeId=""0"" PhysicalOp=""Nested Loops"">
                                            <NestedLoops>
                                                <RelOp NodeId=""1"" PhysicalOp=""Index Seek"">
                                                    <IndexSeek>
                                                        <SeekPredicates>
                                                            <SeekPredicateNew>
                                                                <SeekKeys>
                                                                    <Prefix ScanType=""GT"">
                                                                        <RangeColumns><ColumnReference Column=""[Id]""/></RangeColumns>
                                                                    </Prefix>
                                                                </SeekKeys>
                                                                <ScalarOperator ScalarString=""[Id] &gt; 1""/>
                                                            </SeekPredicateNew>
                                                        </SeekPredicates>
                                                    </IndexSeek>
                                                </RelOp>
                                                <RelOp NodeId=""2"" PhysicalOp=""Table Scan""></RelOp>
                                            </NestedLoops>
                                        </RelOp>
                                        <RelOp NodeId=""3"" PhysicalOp=""Nested Loops""><NestedLoops></NestedLoops></RelOp>
                                        
                                        <!-- Thread Skew -->
                                        <RelOp NodeId=""4"" PhysicalOp=""Sort"">
                                            <Warnings><SpillToTempDb/></Warnings>
                                            <RunTimeInformation>
                                                <RunTimeCountersPerThread Thread=""1"" ActualRows=""10"" />
                                                <RunTimeCountersPerThread Thread=""2"" ActualRows=""10"" />
                                                <RunTimeCountersPerThread Thread=""3"" ActualRows=""2000"" />
                                            </RunTimeInformation>
                                        </RelOp>
                                        
                                        <!-- Wide Table Scan -->
                                        <RelOp NodeId=""5"" PhysicalOp=""Table Scan"" EstimateRows=""2000"" TableCardinality=""2000"">
                                           <TableScan><Object Database=""[DB]"" Schema=""[dbo]"" Table=""[T]""/></TableScan>
                                        </RelOp>
                                        
                                        <!-- Residual Predicate -->
                                        <RelOp NodeId=""6"" PhysicalOp=""Index Seek"">
                                            <IndexSeek>
                                                <SeekPredicates><SeekPredicateNew><ScalarOperator ScalarString=""[Id]=1""/></SeekPredicateNew></SeekPredicates>
                                            </IndexSeek>
                                            <Predicate><ScalarOperator ScalarString=""[B]=2""/></Predicate>
                                            <RunTimeInformation>
                                                <RunTimeCountersPerThread Thread=""0"" ActualRows=""10"" ActualRowsRead=""5000"" />
                                            </RunTimeInformation>
                                        </RelOp>
                                        
                                        <!-- UDF Bomb -->
                                        <RelOp NodeId=""7"" PhysicalOp=""Table Valued Function"" LogicalOp=""Table Valued Function"" EstimateRows=""10"">
                                            <RunTimeInformation>
                                                <RunTimeCountersPerThread Thread=""0"" ActualRows=""2000"" ActualExecutions=""1"" />
                                            </RunTimeInformation>
                                        </RelOp>
                                        
                                    </QueryPlan>
                                    </StmtSimple></Statements></Batch></BatchSequence>
                                  </ShowPlanXML>";
            var doc = XDocument.Parse(xmlContent);
            string report = PlanDiagnosticAnalyzer.GenerateDiagnosticReport(doc, ns);

            report.Should().Contain("嵌套循环 + 不等式查找");
            report.Should().Contain("线程倾斜");
            report.Should().Contain("宽表扫描");
            report.Should().Contain("残差谓词");
            report.Should().Contain("表变量性能警告");
        }
    }
}
