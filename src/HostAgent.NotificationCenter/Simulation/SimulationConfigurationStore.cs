using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed class SimulationConfigurationStore
{
    private readonly object _gate = new();
    private readonly TimeProvider _clock;
    private SimulationReadback _current;

    public SimulationConfigurationStore(SimulationConfigurationSeed seed, TimeProvider? clock = null)
    {
        ArgumentNullException.ThrowIfNull(seed);
        _clock = clock ?? TimeProvider.System;
        _current = CreateSeedReadback(seed);
    }

    public SimulationReadback Read()
    {
        lock (_gate)
        {
            return _current;
        }
    }

    public SimulationChangeResult Commit(
        SimulationChangeRequest? request,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate)
        {
            var current = _current;
            if (request is null)
            {
                return SimulationChangeResult.Failure(current, SimulationCodes.RequestMissing);
            }

            if (!request.Confirmed)
            {
                return SimulationChangeResult.Failure(current, SimulationCodes.ConfirmationRequired);
            }

            if (!current.IsAvailable)
            {
                return SimulationChangeResult.Failure(current, AvailabilityCode(current.Availability));
            }

            var expected = request.ExpectedTarget;
            if (expected is null || !expected.IsValid)
            {
                return SimulationChangeResult.Failure(current, SimulationCodes.TargetMismatch);
            }

            if (!string.Equals(expected.TargetId, current.Target!.TargetId, StringComparison.Ordinal))
            {
                return SimulationChangeResult.Failure(current, SimulationCodes.TargetMismatch);
            }

            if (expected.Revision != current.Target.Revision)
            {
                return SimulationChangeResult.Failure(current, SimulationCodes.RevisionConflict);
            }

            var validation = NotificationPreferencesValidator.Validate(request.ProposedPreferences);
            if (!validation.IsValid || request.ProposedPreferences is null)
            {
                return SimulationChangeResult.Failure(
                    current,
                    SimulationCodes.PreferencesInvalid,
                    validation.Issues);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var nextTarget = new ConfigTarget(current.Target.TargetId, current.Target.Revision + 1);
            _current = SimulationReadback.CreateAvailable(
                nextTarget,
                request.ProposedPreferences,
                _clock.GetUtcNow());
            return SimulationChangeResult.Success(_current);
        }
    }

    private SimulationReadback CreateSeedReadback(SimulationConfigurationSeed seed)
    {
        return seed.Availability switch
        {
            SimulationConfigAvailability.Missing => SimulationReadback.CreateMissing(
                seed.ReasonCode ?? SimulationCodes.ConfigurationMissing),
            SimulationConfigAvailability.Corrupt => SimulationReadback.CreateCorrupt(
                seed.ReasonCode ?? SimulationCodes.ConfigurationCorrupt),
            SimulationConfigAvailability.Uncertain => SimulationReadback.CreateUncertain(
                seed.ReasonCode ?? SimulationCodes.ConfigurationUncertain),
            SimulationConfigAvailability.Available => CreateAvailableSeedReadback(seed),
            _ => SimulationReadback.CreateCorrupt(SimulationCodes.SeedInvalid)
        };
    }

    private SimulationReadback CreateAvailableSeedReadback(SimulationConfigurationSeed seed)
    {
        if (seed.Target is null || !seed.Target.IsValid || seed.Preferences is null)
        {
            return SimulationReadback.CreateCorrupt(SimulationCodes.SeedInvalid);
        }

        var validation = NotificationPreferencesValidator.Validate(seed.Preferences);
        if (!validation.IsValid)
        {
            return SimulationReadback.CreateCorrupt(SimulationCodes.SeedInvalid);
        }

        return SimulationReadback.CreateAvailable(
            seed.Target,
            seed.Preferences,
            seed.SavedAtUtc ?? _clock.GetUtcNow());
    }

    private static string AvailabilityCode(SimulationConfigAvailability availability) => availability switch
    {
        SimulationConfigAvailability.Missing => SimulationCodes.ConfigurationMissing,
        SimulationConfigAvailability.Corrupt => SimulationCodes.ConfigurationCorrupt,
        SimulationConfigAvailability.Uncertain => SimulationCodes.ConfigurationUncertain,
        _ => SimulationCodes.ConfigurationUncertain
    };
}
