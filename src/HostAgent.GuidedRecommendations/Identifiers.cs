using System.Diagnostics.CodeAnalysis;
using System.Globalization;

namespace HostAgent.GuidedRecommendations;

public enum RecommendationCodeKind
{
    Unsupported,
    SustainedCpu,
    SustainedMemory,
    DiskSpace,
    AnalyzeCrash,
    InspectServiceFailure
}

public sealed record DriveLetter
{
    private DriveLetter(char value) => Value = value;

    public char Value { get; }

    public string StableId => Value + ":";

    public static DriveLetter Create(char value)
    {
        if (!char.IsAsciiLetter(value))
            throw new ArgumentOutOfRangeException(nameof(value), "Drive letter must be an ASCII letter.");
        return new DriveLetter(char.ToUpperInvariant(value));
    }

    public static bool TryParse(string? value, [NotNullWhen(true)] out DriveLetter? drive)
    {
        drive = null;
        if (string.IsNullOrEmpty(value) || !char.IsAsciiLetter(value[0]))
            return false;
        if (value.Length is not (2 or 3) || value[1] != ':')
            return false;
        if (value.Length == 3 && value[2] != '\\')
            return false;
        drive = Create(value[0]);
        return true;
    }

    public override string ToString() => StableId;
}

public sealed record IncidentId
{
    private IncidentId(Guid value) => Value = value;

    public Guid Value { get; }

    public string StableId => Value.ToString("N", CultureInfo.InvariantCulture);

    public static IncidentId Create(Guid value)
    {
        if (value == Guid.Empty)
            throw new ArgumentException("Incident identifier must not be empty.", nameof(value));
        return new IncidentId(value);
    }

    public static bool TryParse(string? value, [NotNullWhen(true)] out IncidentId? incidentId)
    {
        incidentId = null;
        if (!Guid.TryParseExact(value, "N", out var parsed) || parsed == Guid.Empty)
            return false;
        incidentId = new IncidentId(parsed);
        return true;
    }

    public override string ToString() => StableId;
}

public sealed record RecommendationCode
{
    private RecommendationCode(RecommendationCodeKind kind, DriveLetter? drive, string stableId)
    {
        if (!Enum.IsDefined(kind))
            throw new ArgumentOutOfRangeException(nameof(kind));
        if (kind == RecommendationCodeKind.DiskSpace && drive is null)
            throw new ArgumentNullException(nameof(drive));
        if (kind != RecommendationCodeKind.DiskSpace && drive is not null)
            throw new ArgumentException("Only disk-space codes may carry a drive letter.", nameof(drive));
        if (string.IsNullOrWhiteSpace(stableId))
            throw new ArgumentException("Stable identifier must not be empty.", nameof(stableId));
        Kind = kind;
        Drive = drive;
        StableId = stableId;
    }

    public RecommendationCodeKind Kind { get; }

    public DriveLetter? Drive { get; }

    public string StableId { get; }

    public static RecommendationCode Unsupported { get; } = new(RecommendationCodeKind.Unsupported, null, "unsupported");

    public static RecommendationCode SustainedCpu { get; } = new(RecommendationCodeKind.SustainedCpu, null, "sustained_cpu");

    public static RecommendationCode SustainedMemory { get; } = new(RecommendationCodeKind.SustainedMemory, null, "sustained_memory");

    public static RecommendationCode AnalyzeCrash { get; } = new(RecommendationCodeKind.AnalyzeCrash, null, "analyze_crash");

    public static RecommendationCode InspectServiceFailure { get; } = new(RecommendationCodeKind.InspectServiceFailure, null, "inspect_service_failure");

    public static RecommendationCode DiskSpace(DriveLetter drive)
    {
        ArgumentNullException.ThrowIfNull(drive);
        return new RecommendationCode(RecommendationCodeKind.DiskSpace, drive, "disk_space:" + drive.StableId);
    }

    public static bool TryParse(string? value, [NotNullWhen(true)] out RecommendationCode? code)
    {
        code = null;
        if (string.IsNullOrEmpty(value))
            return false;
        if (string.Equals(value, "sustained_cpu", StringComparison.Ordinal))
        {
            code = SustainedCpu;
            return true;
        }
        if (string.Equals(value, "sustained_memory", StringComparison.Ordinal))
        {
            code = SustainedMemory;
            return true;
        }
        if (string.Equals(value, "analyze_crash", StringComparison.Ordinal))
        {
            code = AnalyzeCrash;
            return true;
        }
        if (string.Equals(value, "inspect_service_failure", StringComparison.Ordinal))
        {
            code = InspectServiceFailure;
            return true;
        }
        const string diskPrefix = "disk_space:";
        if (value.StartsWith(diskPrefix, StringComparison.Ordinal)
            && DriveLetter.TryParse(value[diskPrefix.Length..], out var drive))
        {
            code = DiskSpace(drive);
            return true;
        }
        return false;
    }

    public static RecommendationCode Parse(string value)
        => TryParse(value, out var code) ? code : throw new FormatException("Unsupported recommendation code.");

    public override string ToString() => StableId;
}
