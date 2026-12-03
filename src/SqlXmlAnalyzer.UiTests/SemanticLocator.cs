using System.Text.Json;

namespace SqlXmlAnalyzer.UiTests;

// The live adapter supplies candidates from the requested UIA container only.
// Keeping identity/pattern selection pure lets negative tests exercise the same policy.
public sealed record SemanticCandidate<T>(T Value, string Scope, string Identity, string Type, bool HasPattern);

public static class SemanticLocator
{
    // Only an absent asynchronous load target is pending. Ambiguity and provider errors
    // are still immediate failures; the caller retains its bounded wait and observations.
    public static T? DuringLoad<T>(IEnumerable<SemanticCandidate<T>> candidates, string scope, string identity, string type) where T : class
    {
        var all = candidates.ToArray();
        return all.Length == 0 ? null : Unique(all, scope, identity, type);
    }

    public static T Unique<T>(IEnumerable<SemanticCandidate<T>> candidates, string scope, string identity, string type)
    {
        var all = candidates.ToArray();
        var matches = all.Where(c => c.Scope == scope && c.Identity == identity && c.Type == type && c.HasPattern).ToArray();
        if (matches.Length != 1)
            throw new ProbeIssue("FAIL", "HARNESS_DEFECT", $"Unique locator expected 1, actual {matches.Length}; scope={scope}; identity={identity}; type={type}; candidates=" +
                JsonSerializer.Serialize(all.Select(c => new { c.Scope, c.Identity, c.Type, c.HasPattern })));
        return matches.Single().Value;
    }

    public static void Ready(int? processId, int expectedPid, bool? enabled, bool? offscreen)
    {
        if (processId != expectedPid || enabled != true || offscreen == true)
            throw new ProbeIssue("BLOCKED", "UNCONFIRMED", $"UIA readiness: expected pid={expectedPid}, enabled=true; actual pid={processId}, enabled={enabled}, offscreen={offscreen}; unknown is not assumed enabled/visible");
    }
}
