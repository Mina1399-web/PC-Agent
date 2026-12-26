namespace HostAgent.PowerDiagnostics.Models;

public enum DataAvailability
{
    Available,
    Partial,
    Unavailable
}

public enum PowerSourceKind
{
    Unknown,
    Ac,
    Battery
}

public enum BatteryChargingState
{
    Unknown,
    NoBattery,
    Charging,
    Discharging,
    NotCharging
}

public enum BatteryChargeLevel
{
    Unknown,
    Normal,
    High,
    Low,
    Critical
}

public enum DiagnosticsRunState
{
    Succeeded,
    Error,
    Canceled
}

public enum PowerTimeoutKind
{
    Unknown,
    Unavailable,
    Never,
    Timed
}

public enum HibernateAvailability
{
    Unknown,
    Unsupported,
    Disabled,
    Available
}

public enum PowerCfgVerificationStatus
{
    NotRun,
    Match,
    Mismatch,
    Partial,
    Unavailable
}
