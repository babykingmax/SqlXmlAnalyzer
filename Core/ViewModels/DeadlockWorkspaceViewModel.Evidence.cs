using System;
using System.Collections.Generic;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using SqlXmlAnalyzer.Core.Services;

namespace SqlXmlAnalyzer.Core.ViewModels;

public sealed partial class DeadlockWorkspaceViewModel
{
    public string SelectionFacts => SourceTarget == null ? "选择进程、资源或关系以查看事实。" :
        SelectedRelation is { } relation ? relation.Summary :
        SourceTarget.Process is { } process ? ProcessIdentity(process) + "\n原始进程属性（未列出的字段未采集）：\n" +
            string.Join("\n", process.RawFields.Select(attribute => attribute.Key + " = " + Present(attribute.Value))) :
        SourceTarget.Resource is { } resource ? SelectionIdentity + "\n资源身份：" + Present(resource.ResourceKey) +
            "\n原始资源属性（未列出的字段未采集）：\n" + string.Join("\n", resource.RawFields.Select(attribute => attribute.Key + " = " + Present(attribute.Value))) :
        "对应对象缺失；请核对来源 XML。";
    public string DiagnosticAdvice => SelectedPattern == null ? "选择已有诊断以查看依据、建议及限制。" :
        new DeadlockSelectionDetailService().BuildPatternDetail(SelectedPattern);
    public string DiagnosticContext => SelectedPattern == null ? "尚未选择诊断。" :
        "当前保留诊断：" + SelectedPattern.TypeName + (SelectedEvidence == null ? "；当前对象为手动选择，未标作该诊断证据。" : "；当前对象来自选中的诊断证据。");

    private XElement? ProcessElement => !_sourceChanged && SourceTarget?.Process?.Source is { } source ? _sources.GetValueOrDefault(source.XmlPath) : null;
    private XElement? InputBuffer => ProcessElement?.Elements().FirstOrDefault(element => element.Name.LocalName == "inputbuf");
    private XElement? ExecutionStackElement => ProcessElement?.Elements().FirstOrDefault(element => element.Name.LocalName == "executionStack");
    private string ProcessEvidencePrompt => _sourceChanged ? "原始 XML 已改变，请重新分析。" : SourceTarget == null ?
        "尚未选择对象。" : SourceTarget.Process == null ? "当前为资源或等待依赖；请通过关系中的“查看等待者／持有者”选择进程。" : "未采集可定位的进程 XML。";
    public string SqlEvidence => InputBuffer is { } input ? (string.IsNullOrWhiteSpace(input.Value) ? "已采集 inputbuf，但内容为空。" : input.Value) :
        ProcessElement == null ? ProcessEvidencePrompt : "当前进程未采集 inputbuf；不借用执行栈或其他进程 SQL。";
    public string SqlEvidenceSource => DescribeProcessField(InputBuffer, "inputbuf");
    public string StackEvidenceSource => DescribeProcessField(ExecutionStackElement, "executionStack");
    public string StackEvidence
    {
        get
        {
            if (ExecutionStackElement is not { } stack) return ProcessElement == null ? ProcessEvidencePrompt : "当前进程未采集 executionStack。";
            var frames = stack.Elements().Where(element => element.Name.LocalName == "frame").ToArray();
            if (frames.Length == 0) return "已采集 executionStack，但没有 frame。";
            return string.Join("\n\n", frames.Select((frame, index) =>
                $"frame {index + 1} · 过程 {Present((string?)frame.Attribute("procname"))} · 行号 {Present((string?)frame.Attribute("line"))}\n" +
                DescribeElement(frame) + "\n" + (string.IsNullOrWhiteSpace(frame.Value) ? "未采集语句文本。" : frame.Value)));
        }
    }
    public string XmlEvidence => _sourceChanged ? "原始 XML 已改变，请重新分析。" :
        string.IsNullOrWhiteSpace(SourceTarget?.Xml) ? "当前对象未采集可定位 XML。" : SourceTarget.Xml;
    public string XmlEvidenceSource => SourceTarget == null ? "尚未选择 XML 来源。" :
        SourceSummary + "\n" + SelectionIdentity + "\nXML 来源：" + SourceTarget.Description;

    private string DescribeProcessField(XElement? element, string field) => SourceTarget?.Process is not { } process ?
        field + "：" + ProcessEvidencePrompt : SourceSummary + "\n" + ProcessIdentity(process) + " · " + field + "\n" +
        (element == null ? "未采集可定位的 " + field + " 来源。" : DescribeElement(element));

    private string DescribeElement(XElement element)
    {
        var key = _sources.FirstOrDefault(pair => ReferenceEquals(pair.Value, element)).Key;
        if (key == null) return "未采集来源位置。";
        var path = _sourcePaths.GetValueOrDefault(key) ?? key;
        var line = (IXmlLineInfo)element;
        return $"事件 {SelectedEvent?.Index} · {path}" + (line.HasLineInfo() ? $" · XML 行 {line.LineNumber}，列 {line.LinePosition}" : " · 未采集行列位置");
    }

    private void NotifyEvidencePresentation()
    {
        foreach (string name in new[] { nameof(SelectionFacts), nameof(DiagnosticAdvice), nameof(DiagnosticContext),
            nameof(SqlEvidence), nameof(SqlEvidenceSource), nameof(StackEvidence), nameof(StackEvidenceSource), nameof(XmlEvidence), nameof(XmlEvidenceSource) })
            base.OnPropertyChanged(name);
    }
}
