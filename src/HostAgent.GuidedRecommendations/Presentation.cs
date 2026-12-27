namespace HostAgent.GuidedRecommendations;

public enum GuidedLanguage
{
    Czech,
    English,
    German
}

public enum RecommendationSeverity
{
    Info,
    Warning,
    Critical
}

public enum EvidenceState
{
    Current,
    Stale,
    Partial,
    Denied
}

public sealed record LocalizedText
{
    public const int MaxLength = 1200;

    public LocalizedText(string czech, string english, string german)
    {
        Czech = Validate(czech, nameof(czech));
        English = Validate(english, nameof(english));
        German = Validate(german, nameof(german));
    }

    public string Czech { get; }

    public string English { get; }

    public string German { get; }

    public string For(GuidedLanguage language) => language switch
    {
        GuidedLanguage.Czech => Czech,
        GuidedLanguage.English => English,
        GuidedLanguage.German => German,
        _ => throw new ArgumentOutOfRangeException(nameof(language))
    };

    private static string Validate(string value, string parameterName)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new ArgumentException("Localized text must not be empty.", parameterName);
        if (value.Length > MaxLength)
            throw new ArgumentOutOfRangeException(parameterName, "Localized text exceeds the bounded length.");
        return value.Trim();
    }
}

public sealed record RecommendationNarrative
{
    public RecommendationNarrative(
        LocalizedText title,
        LocalizedText observedFacts,
        LocalizedText inferredCause,
        LocalizedText possibleBenefit,
        LocalizedText impact,
        LocalizedText risk,
        LocalizedText nextStep)
    {
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(observedFacts);
        ArgumentNullException.ThrowIfNull(inferredCause);
        ArgumentNullException.ThrowIfNull(possibleBenefit);
        ArgumentNullException.ThrowIfNull(impact);
        ArgumentNullException.ThrowIfNull(risk);
        ArgumentNullException.ThrowIfNull(nextStep);
        Title = title;
        ObservedFacts = observedFacts;
        InferredCause = inferredCause;
        PossibleBenefit = possibleBenefit;
        Impact = impact;
        Risk = risk;
        NextStep = nextStep;
    }

    public LocalizedText Title { get; }

    public LocalizedText ObservedFacts { get; }

    public LocalizedText InferredCause { get; }

    public LocalizedText PossibleBenefit { get; }

    public LocalizedText Impact { get; }

    public LocalizedText Risk { get; }

    public LocalizedText NextStep { get; }
}

public sealed record GuidedRecommendation
{
    public GuidedRecommendation(
        RecommendationCode code,
        GuidedAction declaredAction,
        GuidedRouteTarget? target,
        EvidenceState evidenceState,
        RecommendationSeverity severity,
        RecommendationNarrative narrative,
        IncidentId? incidentId = null)
    {
        ArgumentNullException.ThrowIfNull(code);
        ArgumentNullException.ThrowIfNull(narrative);
        if (!Enum.IsDefined(declaredAction))
            throw new ArgumentOutOfRangeException(nameof(declaredAction));
        if (!Enum.IsDefined(evidenceState))
            throw new ArgumentOutOfRangeException(nameof(evidenceState));
        if (!Enum.IsDefined(severity))
            throw new ArgumentOutOfRangeException(nameof(severity));
        Code = code;
        DeclaredAction = declaredAction;
        Target = target;
        EvidenceState = evidenceState;
        Severity = severity;
        Narrative = narrative;
        IncidentId = incidentId;
    }

    public RecommendationCode Code { get; }

    public GuidedAction DeclaredAction { get; }

    public GuidedRouteTarget? Target { get; }

    public EvidenceState EvidenceState { get; }

    public RecommendationSeverity Severity { get; }

    public RecommendationNarrative Narrative { get; }

    public IncidentId? IncidentId { get; }
}

public interface IGuidedRecommendationAdapter<in TSource>
{
    GuidedRecommendation Adapt(TSource source);
}
