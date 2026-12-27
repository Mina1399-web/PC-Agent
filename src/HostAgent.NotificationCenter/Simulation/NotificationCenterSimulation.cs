using HostAgent.NotificationCenter.Models;

namespace HostAgent.NotificationCenter.Simulation;

public sealed class NotificationCenterSimulation
{
    private readonly SimulationConfigurationStore _store;
    private readonly MockReceiptHistory _history = new();
    private readonly MockCooldownState _cooldowns;
    private readonly SimulatedDeliveryService _delivery;

    public NotificationCenterSimulation(
        SimulationConfigurationSeed seed,
        TimeProvider? clock = null,
        int cooldownCapacity = MockCooldownState.DefaultMaxEntries)
    {
        ArgumentNullException.ThrowIfNull(seed);
        Clock = clock ?? TimeProvider.System;
        Policy = seed.Policy ?? SimulatedPolicySnapshot.Unknown;
        Credentials = seed.Credentials ?? SyntheticCredentialFlags.AllUnknown;
        _store = new SimulationConfigurationStore(seed, Clock);
        _cooldowns = new MockCooldownState(cooldownCapacity);
        _delivery = new SimulatedDeliveryService(_store, Policy, Credentials, _history, Clock, _cooldowns);
    }

    public TimeProvider Clock { get; }

    public SimulatedPolicySnapshot Policy { get; }

    public SyntheticCredentialFlags Credentials { get; }

    public SimulationReadback Readback => _store.Read();

    public PolicyEvaluation EvaluatePolicy() => PolicyEvaluator.Evaluate(Policy);

    public IReadOnlyList<ChannelOverview> ReadOverview()
    {
        var readback = Readback;
        var policy = EvaluatePolicy();
        var overview = new List<ChannelOverview>(NotificationChannelCatalog.All.Count);
        foreach (var definition in NotificationChannelCatalog.All)
        {
            var desired = readback.Preferences?.IsEnabled(definition.Channel) ?? false;
            var decision = policy.For(definition.Channel);
            var credentials = Credentials.For(definition.Channel);
            var eligibility = EligibilityEvaluator.Evaluate(
                readback.Preferences,
                readback,
                policy,
                Credentials,
                definition.Channel);
            overview.Add(new ChannelOverview(
                definition,
                desired,
                decision,
                credentials,
                eligibility,
                readback));
        }

        return Array.AsReadOnly(overview.ToArray());
    }

    public ChannelEligibility EvaluateProposed(NotificationPreferences? preferences, NotificationChannel channel) =>
        EligibilityEvaluator.Evaluate(
            preferences,
            Readback,
            EvaluatePolicy(),
            Credentials,
            channel);

    public EventEligibility EvaluateEvent(
        SimulatedEventDefinition? eventDefinition,
        NotificationChannel channel,
        NotificationPreferences? preferences = null) =>
        NotificationEventEligibilityEvaluator.EvaluateEvent(
            eventDefinition,
            channel,
            preferences ?? Readback.Preferences,
            Readback,
            EvaluatePolicy(),
            Credentials);

    public PayloadBuildResult BuildSamplePayload(NotificationChannel channel)
    {
        var now = Clock.GetUtcNow();
        return channel == NotificationChannel.Heartbeat
            ? SimulatedPayloadBuilder.BuildHeartbeatPayload(AgentHealthState.Degraded, now)
            : SimulatedPayloadBuilder.BuildEventPayload(channel, SimulatedEventCatalog.SampleThermalPressure, now);
    }

    public SimulationChangeResult Save(
        SimulationChangeRequest? request,
        CancellationToken cancellationToken = default) =>
        _store.Commit(request, cancellationToken);

    public SimulationReceipt RunTest(
        SimulationTestRequest? request,
        CancellationToken cancellationToken = default) =>
        _delivery.RunTest(request, cancellationToken);

    public IReadOnlyList<SimulationReceipt> ReadMockHistory(int limit = 20) =>
        _history.ReadRecent(limit);

    public bool MockHistoryIsSeparateFromProduct => _history.IsSeparateFromProductHistory;
}
