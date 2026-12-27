namespace HostAgent.AutomationCenter;

public static class AutomationConstants
{
    public const string SimulationLabel = "SIMULATION";
    public const string SyntheticTargetPrefix = "synthetic://";
    public const int DefaultMaxHistoryReceipts = 50;
    public const int MinHistoryReceipts = 1;
    public const int MaxHistoryReceipts = 200;
    public const int DefaultMaxLedgerEvents = 512;
    public const int MinLedgerEvents = 16;
    public const int MaxLedgerEvents = 4096;
    public const int DefaultMaxIssuedPreviews = 512;
}
