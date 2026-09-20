using SqlXmlAnalyzer.Core.Diagnostics;

namespace SqlXmlAnalyzer.Application.Services;

public static class SqlFailurePolicy
{
    public static OperationFailure Classify(int errorNumber, bool userCanceled = false, bool budgetExceeded = false)
    {
        if (budgetExceeded) return OperationFailureClassifier.Classify(new OperationBudgetExceededException());
        if (userCanceled) return OperationFailureClassifier.Classify(new OperationCanceledException());
        return errorNumber switch
        {
            -2 => OperationFailureClassifier.Classify(new TimeoutException()),
            18456 or 18452 => new(FailureKind.PermissionDenied, "DB_AUTHENTICATION_FAILED", "数据库身份验证失败，请检查凭据。", true, false),
            229 or 230 or 262 or 297 => new(FailureKind.PermissionDenied, "DB_PERMISSION_DENIED", "数据库权限不足。", true, false),
            64 or 233 or 10053 or 10054 or 10060 => new(FailureKind.Unexpected, "DB_CONNECTION_FAILED", "数据库连接已中断。", true, false),
            _ => new(FailureKind.Unexpected, "DB_ERROR_UNKNOWN", "数据库返回未分类错误，操作已失败。", false, true)
        };
    }
}
