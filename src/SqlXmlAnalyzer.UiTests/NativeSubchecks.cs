namespace SqlXmlAnalyzer.UiTests;

public sealed record NativeSubcheck(string RunId, string? AppManifestSHA256, string? ProbeManifestSHA256,
    string Requirement, string Item, string Expected, string Actual, string Outcome, string Reason,
    DateTimeOffset TimestampUtc, string[] Evidence);

public static class NativeSubchecks
{
    public static string[] Required(string requirement) => requirement switch
    {
        "U01" => ["InitialIdentity", "VictimC", "VictimA", "SameSpidDifferentEcid"],
        "U02" => ["SingleClick", "BelowThreshold", "Drag", "DoubleClickVisible", "HandlerCount"],
        "U03" => ["Pan", "Zoom", "OrdinarySelection", "LocateSelection", "LocateVictim", "Fit"],
        "U04" => ["WaitRelation", "ExplicitOwner", "DistinctResource", "RawSingleEndpoint"],
        "U05" => ["LongInput", "ResizeReader", "HorizontalScroll", "FullCopy", "Wrap", "StackPresent", "MissingFields", "LongResource"],
        "U06" => ["Prepare", "StackTab", "XmlTab", "SqlTab", "Splitter", "SpaceEnter", "CloseReturnFocus", "Tab", "ShiftTab", "F6", "ShiftF6", "Down", "Up", "NarrowPanels"],
        "U07" => ["DiagnosticEvidence", "ManualObject", "ReturnEvidence"],
        "U08" => ["Event2", "Event1Return", "Event2Return", "SwitchIntermediateStates", "MissingEventFields", "NoVictim", "Empty", "ReadFailure", "Partial", "Cancellation", "Recovery"],
        "U09" => ["Reading", "Browse", "Tab", "ShiftTab", "F6", "ShiftF6", "Panels", "Splitter", "NativeResize", "ConfigurationRestored"],
        "U10" => ["Batch2Cursor", "Batch1Return", "Diagnostic", "FirstStatement", "SecondStatement", "BranchesLoad", "BranchNode4", "BranchNode1", "SixJoinsLoad", "SixJoinsLeaf", "SixJoinsRoot", "ReturnDeadlock"], _ => []
    };
    public static string Outcome(RunResult run, string requirement)
    {
        var records = run.Subchecks.Where(s => s.Requirement == requirement).ToArray();
        var required = Required(requirement);
        if (required.Length == 0) return "NOT_RUN";
        if (records.Any(s => s.RunId != run.RunId || s.AppManifestSHA256 != run.AppManifestSHA256
            || s.ProbeManifestSHA256 != run.ProbeManifestSHA256 || !required.Contains(s.Item, StringComparer.Ordinal))
            || records.GroupBy(s => s.Item).Any(g => g.Count() != 1)) return "FAIL";
        if (records.Any(s => s.Outcome == "FAIL")) return "FAIL";
        if (records.Any(s => s.Outcome == "BLOCKED")) return "BLOCKED";
        if (required.Any(id => records.All(s => s.Item != id)) || records.Any(s => s.Outcome == "NOT_RUN"
            || string.IsNullOrWhiteSpace(s.Actual) || s.Actual.Trim() == "NOT_RUN")) return "NOT_RUN";
        if (records.Any(s => s.Actual == "NOT_OBSERVABLE" || s.Outcome == "NEEDS_REVIEW")) return "NEEDS_REVIEW";
        if (records.Any(s => s.Outcome == "PASS" && (s.Evidence.Length == 0 || s.Evidence.Any(string.IsNullOrWhiteSpace)))) return "NEEDS_REVIEW";
        // The frozen application has no externally readable handler invocation counter.
        // Neither a visible panel nor manual review can supply this missing measurement.
        if (requirement == "U02") return "NEEDS_REVIEW";
        return records.Length > 0 && records.All(s => s.Outcome == "PASS") ? "PASS" : "NOT_RUN";
    }
    public static void Enforce(RunResult run)
    {
        foreach (string requirement in NativeAcceptance.Requirements(run.CaseId).Where(r => Required(r).Length > 0))
        {
            foreach (string item in Required(requirement).Where(item => !run.Subchecks.Any(s => s.Requirement == requirement && s.Item == item)))
                run.Subchecks.Add(new(run.RunId, run.AppManifestSHA256, run.ProbeManifestSHA256, requirement, item,
                    "Required native observation", "NOT_RUN", "NOT_RUN", "PREREQUISITE_NOT_COMPLETED", DateTimeOffset.UtcNow, []));
            int index = run.Steps.FindIndex(s => s.Step == requirement);
            if (index < 0 || run.Steps[index].Outcome is "FAIL" or "BLOCKED" or "NOT_RUN") continue;
            string outcome = Outcome(run, requirement);
            run.Steps[index] = run.Steps[index] with { Outcome = outcome, Classification = outcome == "PASS" ? "NONE" : "UNCONFIRMED" };
        }
        int workflow = run.Steps.FindIndex(s => s.Step == "Workflow");
        if (workflow >= 0 && run.Steps[workflow].Outcome is "PASS" or "NEEDS_REVIEW")
        {
            string outcome = EvidenceBundle.Aggregate(run.Steps.Where(s => NativeAcceptance.Requirements(run.CaseId).Contains(s.Step)), NativeAcceptance.Requirements(run.CaseId));
            if (run.Steps.Any(s => s.Outcome == "FAIL")) outcome = "FAIL";
            else if (run.Steps.Any(s => s.Outcome == "BLOCKED")) outcome = "BLOCKED";
            run.Steps[workflow] = run.Steps[workflow] with { Outcome = outcome, Classification = outcome == "PASS" ? "NONE" : "UNCONFIRMED" };
        }
    }
}
