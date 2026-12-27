using HostAgent.NotificationCenter.Localization;
using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public enum SimulationPreset
{
    Normal,
    PushoverPolicyDisabled,
    HeartbeatPolicyDisabled,
    KillSwitch,
    CredentialsAbsent,
    CredentialsUnknown,
    Missing,
    Corrupt,
    Uncertain
}

public static class SimulationPresetFactory
{
    public static SimulationConfigurationSeed Create(SimulationPreset preset, DateTimeOffset savedAtUtc)
    {
        var normal = SimulationConfigurationSeed.Normal(savedAtUtc);
        return preset switch
        {
            SimulationPreset.Normal => normal,
            SimulationPreset.PushoverPolicyDisabled => normal with
            {
                Policy = SimulatedPolicySnapshot.Allowing with { EnablePushover = false }
            },
            SimulationPreset.HeartbeatPolicyDisabled => normal with
            {
                Policy = SimulatedPolicySnapshot.Allowing with { EnableHeartbeat = false }
            },
            SimulationPreset.KillSwitch => normal with { Policy = SimulatedPolicySnapshot.Killed },
            SimulationPreset.CredentialsAbsent => normal with { Credentials = SyntheticCredentialFlags.AllAbsent },
            SimulationPreset.CredentialsUnknown => normal with { Credentials = SyntheticCredentialFlags.AllUnknown },
            SimulationPreset.Missing => SimulationConfigurationSeed.Missing(),
            SimulationPreset.Corrupt => SimulationConfigurationSeed.Corrupt(),
            SimulationPreset.Uncertain => SimulationConfigurationSeed.Uncertain(),
            _ => SimulationConfigurationSeed.Corrupt()
        };
    }

    public static string LabelKey(SimulationPreset preset) => preset switch
    {
        SimulationPreset.Normal => UiText.ScenarioNormal,
        SimulationPreset.PushoverPolicyDisabled => UiText.ScenarioPushoverPolicyDisabled,
        SimulationPreset.HeartbeatPolicyDisabled => UiText.ScenarioHeartbeatPolicyDisabled,
        SimulationPreset.KillSwitch => UiText.ScenarioKillSwitch,
        SimulationPreset.CredentialsAbsent => UiText.ScenarioCredentialsAbsent,
        SimulationPreset.CredentialsUnknown => UiText.ScenarioCredentialsUnknown,
        SimulationPreset.Missing => UiText.ScenarioMissing,
        SimulationPreset.Corrupt => UiText.ScenarioCorrupt,
            SimulationPreset.Uncertain => UiText.ScenarioReadbackUncertain,
        _ => UiText.ScenarioCorrupt
    };
}
