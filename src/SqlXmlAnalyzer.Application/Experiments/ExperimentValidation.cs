using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SqlXmlAnalyzer.Application.Collection;

namespace SqlXmlAnalyzer.Application.Experiments;

public static class ExperimentValidation
{
    public const int MaximumSamples = 512;
    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
    public static string DefinitionHash(ExperimentDefinition definition) => Hash(JsonSerializer.Serialize(definition));
    internal static bool HasCompleteEnvironment(ExperimentEnvironment? environment) => environment != null
        && !string.IsNullOrWhiteSpace(environment.Language) && environment.Language.Length <= 128
        && environment.DateFormat is "mdy" or "dmy" or "ymd" or "ydm" or "myd" or "dym"
        && environment.DateFirst is >= 1 and <= 7
        && environment.SchemaFingerprint is { Length: 64 } hash && hash.All(Uri.IsHexDigit);
    public static void ValidateUser(string user)
    {
        if (!Regex.IsMatch(user ?? "", "\\Asxa_experiment_[A-Za-z0-9_]{1,64}\\z"))
            throw new InvalidDataException("EXPERIMENT_USER_INVALID：使用事先配置的 sxa_experiment_* 受限数据库用户。");
    }
    public static void ValidateTarget(ExperimentTarget target)
    {
        if (target == null || !Regex.IsMatch(target.Database ?? "", "\\ASxaExperiment_[A-Za-z0-9_]{1,80}\\z", RegexOptions.IgnoreCase)
            || string.IsNullOrWhiteSpace(target.Server) || target.Server.Length > 128 || target.DatabaseId <= 4
            || !Guid.TryParse(target.DatabaseGuid, out _) || !Version.TryParse(target.EngineVersion, out var version)
            || version.Major is < 15 or > 17 || target.CompatibilityLevel is < 100 or > 170)
            throw new InvalidDataException("EXPERIMENT_TARGET_INVALID：仅支持 SQL Server 2019～2025 的显式专用 SxaExperiment_* 测试库。");
    }
    public static void Validate(ExperimentDefinition definition)
    {
        if (definition == null) throw new InvalidDataException("EXPERIMENT_DEFINITION_INVALID");
        ValidateTarget(definition.Target); ValidateUser(definition.ExecutionUser);
        if (!definition.TestTargetConfirmed || !definition.CandidatesReviewed || definition.A == null || definition.B == null
            || definition.Parameters.IsDefaultOrEmpty || definition.Parameters.Length > 8
            || definition.Warmups is < 0 or > 3 || definition.Repetitions is < 1 or > 20
            || definition.CommandTimeoutSeconds is < 1 or > 30 || definition.TotalTimeoutSeconds is < 1 or > 600
            || definition.MaximumRows is < 1 or > 100000 || definition.MaximumResultBytes is < 1024 or > 4 * 1024 * 1024
            || definition.DataStateDeclaration == null || definition.DataStateDeclaration.Length > 4096
            || definition.SemanticEvidenceNote == null || definition.SemanticEvidenceNote.Length > 4096)
            throw new InvalidDataException("EXPERIMENT_DEFINITION_INVALID：请确认测试目标、候选及运行预算。");
        foreach (var candidate in new[] { definition.A, definition.B })
            if (string.IsNullOrWhiteSpace(candidate.Name) || candidate.Name.Length > 100) throw new InvalidDataException("EXPERIMENT_CANDIDATE_INVALID");
        var a = ExperimentSqlPolicy.Analyze(definition.A.Sql); var b = ExperimentSqlPolicy.Analyze(definition.B.Sql);
        if (!a.Parameters.Order().SequenceEqual(b.Parameters.Order())) throw new InvalidDataException("EXPERIMENT_PARAMETER_SHAPE：A/B 参数名必须相同。");
        var names = new HashSet<string>(StringComparer.Ordinal);
        string? signature = null;
        foreach (var set in definition.Parameters)
        {
            if (set == null || string.IsNullOrWhiteSpace(set.Name) || set.Name.Length > 100 || !names.Add(set.Name)
                || set.Values.IsDefault || set.Values.Length > 32 || set.Values.Any(p => p == null)
                || !set.Values.Select(p => p.Name).Order().SequenceEqual(a.Parameters.Order()))
                throw new InvalidDataException("EXPERIMENT_PARAMETER_SET_INVALID");
            foreach (var parameter in set.Values) ExperimentSqlPolicy.ToSqlParameter(parameter);
            var current = string.Join(";", set.Values.OrderBy(p => p.Name).Select(p => $"{p.Name}:{p.Type}:{p.Size}:{p.Precision}:{p.Scale}"));
            signature ??= current;
            if (signature != current) throw new InvalidDataException("EXPERIMENT_PARAMETER_SHAPE：所有参数组使用相同声明类型。");
        }
        if (Schedule(definition).Length > MaximumSamples) throw new InvalidDataException("EXPERIMENT_SAMPLE_BUDGET");
        if (definition.ManualIndexChange is { } change)
        {
            if (string.IsNullOrWhiteSpace(change.Note) || change.Note.Length > 4096) throw new InvalidDataException("EXPERIMENT_INDEX_EVIDENCE_INVALID");
            foreach (var capture in new[] { change.Before, change.After })
            {
                if (capture?.Catalog == null || capture.Database?.DatabaseGuid != definition.Target.DatabaseGuid
                    || capture.Database.Server != definition.Target.Server || capture.Database.DatabaseId != definition.Target.DatabaseId)
                    throw new InvalidDataException("EXPERIMENT_INDEX_TARGET_MISMATCH");
                EvidenceArchive.Validate(capture);
            }
            if (change.Before.Catalog!.ObjectId != change.After.Catalog!.ObjectId || change.Before.StartedUtc > change.After.StartedUtc)
                throw new InvalidDataException("EXPERIMENT_INDEX_EVIDENCE_INVALID");
        }
    }

    public static ImmutableArray<ExperimentScheduleEntry> Schedule(ExperimentDefinition definition)
    {
        var entries = ImmutableArray.CreateBuilder<ExperimentScheduleEntry>();
        foreach (var mode in new[] { ExperimentMode.Warmup, ExperimentMode.Measurement, ExperimentMode.ActualPlan })
        {
            for (int p = 0; p < definition.Parameters.Length; p++)
            {
                int repeats = mode switch { ExperimentMode.Warmup => definition.Warmups, ExperimentMode.Measurement => definition.Repetitions, _ => definition.CaptureActualPlans ? 1 : 0 };
                for (int iteration = 0; iteration < repeats; iteration++)
                    foreach (string candidate in iteration % 2 == 0 ? new[] { "A", "B" } : new[] { "B", "A" })
                        entries.Add(new(entries.Count, p, candidate, iteration, mode));
            }
        }
        return entries.ToImmutable();
    }
}
