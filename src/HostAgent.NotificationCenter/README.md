# HostAgent Notification Settings Center (standalone simulation)

This module is a standalone, in-memory simulation of a future user-facing notification settings surface for HostAgent. It is intentionally disconnected from the product service, settings store, credential store, outbox, delivery history, local sender, Pushover transport and heartbeat transport.

## Scope and safety boundaries

- No real notification transport, HTTP client, account linking, recipient entry, URL entry or arbitrary message content is implemented.
- No credential is read, written, displayed or edited. Credentials are represented only by synthetic `Absent`, `Present` or `Unknown` flags.
- No live policy is generated or changed. Policy snapshots are synthetic inputs used to demonstrate fail-closed behaviour.
- No OS setting, registry value, file, service, scheduler or network endpoint is written or contacted.
- The simulation never calls the existing product outbox or delivery history. Its mock receipts are separate, bounded to 50 entries and always labelled `SIMULATION_ONLY_NO_REAL_DELIVERY`.
- The demo is not installed, packaged, signed or connected to the root HostAgent solution.

## Supported contracts represented

The surface distinguishes three channels:

| Channel | Current contract represented | Scope | Credentials |
| --- | --- | --- | --- |
| Local in-app | Supported product contract, simulated here | Local only | Not required |
| Pushover push | Existing `enablePushover` policy flag and `PushoverNotifier` contract, simulated here | Outbound if live | Synthetic presence flags only |
| Heartbeat | Existing `enableHeartbeat` policy flag and heartbeat sender contract, simulated here | Outbound if live | Synthetic presence flags only |

Pushover supports Warning, High and Critical severities. Information severity remains local-only and its Pushover control is disabled. Heartbeat carries only a healthy/degraded state and has no category or severity filters.

Quiet hours and timing/cooldown are visible only as future integration candidates. Their controls are disabled and explicitly marked not live. A synthetic quiet-hours evaluator is included for boundary and time-zone tests, but it is not wired into policy or delivery.

## Preference model and state separation

Preferences are immutable typed records:

- `NotificationPreferences` contains independent local in-app, Pushover and heartbeat preferences.
- `NotificationPreferences.DefaultOff` is the default for every channel.
- Enabling a channel is explicit opt-in.
- Category and severity filters are bounded named masks; unknown bits and empty enabled filters are rejected.

The UI and models keep these states separate:

1. **User desire** - the proposed or saved preference.
2. **Policy allowed** - a synthetic policy decision, including unknown and kill-switch states.
3. **Authoritative readback** - the simulated saved target and exact revision.
4. **Eligibility** - the derived result of preference, policy, readback and credential presence.

Changing controls only changes a draft. A change is committed to the in-memory readback only after validation, review of the exact target and revision, and explicit confirmation. Missing, corrupt, uncertain, stale-revision or target-mismatched readback fails closed.

## Payload minimization and disclosure

The payload preview is generated from synthetic catalog entries only. It contains:

- synthetic event code, category, severity, Pushover priority and UTC minute for event channels;
- healthy/degraded state and UTC minute for heartbeat;
- no free-form message, recipient, token, URL or device identifier.

The overview and test preview disclose whether data would remain local or leave the device if the contract were live. Local-only and outbound channels are visibly distinguished.

## Simulated test delivery and mock history

`SimulatedDeliveryService` produces receipts for success, denied, retryable failure, uncertain and cooldown scenarios. Every receipt includes:

- a `sim-...` identifier;
- `SimulationOnly = true` and `NoRealTransmission = true`;
- the `SIMULATION_ONLY_NO_REAL_DELIVERY` label;
- channel, target revision, outcome, reason code, UTC timestamp and optional retry-after time.

Retryable failure, uncertain and cooldown outcomes suppress immediate retries for the same channel, target and revision. The authoritative cooldown state is kept separately from the bounded mock display history, so unrelated or denied requests that evict old receipts never release an active cooldown. Active cooldowns are pruned only after their deadline; if the bounded cooldown state is at capacity, a new request that would need a gate fails closed with a denied receipt instead of queuing or overwriting an active cooldown. Mock history is newest-first, bounded to 50 entries and explicitly separate from product outbox/delivery history. An uncertain result means the simulated outcome could not be determined; it is never reported as success or as safe to retry immediately.

## Future integration contract (not implemented)

If this surface is later connected to HostAgent, integration must remain behind explicit product approval and preserve the following contract:

1. **Settings and policy** - map `NotificationPreferences` to the existing settings/permission model while keeping the existing `enablePushover` and `enableHeartbeat` policy flags authoritative. Policy evaluation must remain fail-closed for unknown or kill-switch states.
2. **Readback and revisions** - replace the in-memory store with an authoritative settings readback that returns the exact target profile and revision. Every write must require explicit confirmation and must reject stale revisions or target mismatches.
3. **Credentials** - read only presence/absence/unknown status through the existing protected credential boundary. Never expose secret values to the UI or simulation models.
4. **Local sender** - connect local in-app preferences only to the product's existing local notification path. Keep local-only data on-device.
5. **Pushover** - connect outbound preferences only through the existing `PushoverNotifier` and outbox contract. Do not add arbitrary URLs, recipients or message bodies to this settings surface.
6. **Heartbeat** - connect only the existing heartbeat sender and health-state contract. Keep heartbeat payloads limited to health state and timing metadata.
7. **Outbox and history** - continue using the existing product outbox and delivery history. Simulation receipts and mock history must never be merged into product history.
8. **Future candidates** - quiet hours, timing/cooldown and suppression require a separate policy, persistence and audit design before their controls become enabled.
9. **Rollback and audit** - any future write path needs confirmation, revision validation, audit records and a safe rollback/default-off path. This module provides no live write path.

## Offline build and verification

Use only the local NuGet cache:

```powershell
dotnet restore 'tests/HostAgent.NotificationCenter.Tests/HostAgent.NotificationCenter.Tests.csproj' --source $env:USERPROFILE\.nuget\packages --ignore-failed-sources
dotnet build 'tests/HostAgent.NotificationCenter.Tests/HostAgent.NotificationCenter.Tests.csproj' -c Release --no-restore -m:1 -p:UseSharedCompilation=false --disable-build-servers
dotnet test 'tests/HostAgent.NotificationCenter.Tests/HostAgent.NotificationCenter.Tests.csproj' -c Release --no-build --no-restore
dotnet restore 'tools/NotificationCenter.Demo/NotificationCenter.Demo.csproj' --source $env:USERPROFILE\.nuget\packages --ignore-failed-sources
dotnet build 'tools/NotificationCenter.Demo/NotificationCenter.Demo.csproj' -c Release --no-restore -m:1 -p:UseSharedCompilation=false --disable-build-servers
```

The tests cover default-off preferences, exact revision and confirmation, validation, quiet-hour boundaries (including overnight and time zones), channel-independent eligibility, payload privacy, simulated receipt outcomes, retry suppression, corruption/unknown readback, cancellation and localization parity.

## Known limits

- This is a source-level simulation and WPF build target, not runtime acceptance of live HostAgent behaviour.
- The WPF demo has not been exercised as an installed or live product surface.
- The simulation intentionally has no persistence, transport, credential access, network access or product integration.
