namespace SqlXmlAnalyzer.Core.Diagnostics;

public enum FailureBoundary { RecoverableOperation, ProcessTerminating }
public enum FailureKind { Canceled, InvalidInput, PermissionDenied, Timeout, BudgetExceeded, OutputWriteFailed, Unexpected, Fatal }
public sealed record OperationFailure(FailureKind Kind, string Code, string SafeMessage, bool CanContinue, bool RequiresDump);
public sealed class OperationBudgetExceededException : TimeoutException
{
    public OperationBudgetExceededException() : base("Operation budget exceeded.") { }
}

public static class OperationFailureClassifier
{
    public static OperationFailure Classify(Exception exception, FailureBoundary boundary = FailureBoundary.RecoverableOperation, bool writingOutput = false)
    {
        if (boundary == FailureBoundary.ProcessTerminating)
            return new(FailureKind.Fatal, "UNEXPECTED_ERROR", "应用无法安全继续，请保存诊断材料后重启。", false, true);
        return exception switch
        {
            OperationBudgetExceededException => new(FailureKind.BudgetExceeded, "BUDGET_EXCEEDED", "操作预算已耗尽。", true, false),
            TimeoutException => new(FailureKind.Timeout, "DB_TIMEOUT", "操作超时，请检查连接或缩小操作范围。", true, false),
            OperationCanceledException => new(FailureKind.Canceled, "OPERATION_CANCELED", "操作已取消。", true, false),
            UnauthorizedAccessException => new(FailureKind.PermissionDenied, "PERMISSION_DENIED", "无权访问资源，请检查权限。", true, false),
            IOException when writingOutput => new(FailureKind.OutputWriteFailed, "OUTPUT_WRITE_FAILED", "保存失败，原文件应保持不变，请检查目标位置。", true, false),
            IOException or InvalidDataException or System.Xml.XmlException or System.Text.DecoderFallbackException or System.Text.EncoderFallbackException =>
                new(FailureKind.InvalidInput, "INPUT_INVALID", "无法读取输入，请检查格式及访问权限。", true, false),
            _ => new(FailureKind.Unexpected, "UNEXPECTED_ERROR", "操作失败，请检查诊断记录。", false, true)
        };
    }
}
