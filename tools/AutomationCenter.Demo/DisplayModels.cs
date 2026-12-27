namespace HostAgent.AutomationCenter.Demo;

public sealed record RuleOverviewItem(
    RuleId RuleId,
    string Name,
    string State,
    string Suggestion,
    string LastRun);

public sealed record DetailRow(string Label, string Value);

public sealed record ScenarioOption(SyntheticScenarioKind Kind, string Display)
{
    public override string ToString() => Display;
}

public sealed record LanguageOption(string Code, string Display)
{
    public override string ToString() => Display;
}

public sealed record HistoryDisplayItem(
    string SimulationBadge,
    string Summary,
    string Outcome,
    string Readback,
    string Failure,
    string NextStep,
    string Escalation,
    string Reversible,
    string Disk);
