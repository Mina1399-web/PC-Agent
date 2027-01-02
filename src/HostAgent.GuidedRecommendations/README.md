# Guided Recommendations Center

This library is a standalone, read-only presentation and route-readiness layer for recommendations that have already been emitted by the existing HostAgent engine. It does not detect conditions, change thresholds, or navigate the existing product UI.

## Route allowlist

| Recommendation code | Guided action | Typed route target | Route stable ID |
|---|---|---|---|
| `sustained_cpu` | `Startup` | `StartupRouteTarget.Instance` | `startup` |
| `sustained_memory` | `Apps` | `AppsRouteTarget.Instance` | `apps` |
| `disk_space:<drive>` | `Storage` | `StorageRouteTarget(drive)` | `storage:<drive>` |
| `analyze_crash` | `Investigate` | `InvestigateRouteTarget(incident)` | `investigate:<incident-id>` |
| `inspect_service_failure` | `Investigate` | `InvestigateRouteTarget(incident)` | `investigate:<incident-id>` |

`GuidedRecommendationCenter.Preview` refuses navigation for unsupported codes, missing typed routes, unavailable or unknown routes, target or action mismatches, and stale, partial, or denied evidence. A preview is ready only when the code, action, exact target, route capability, and current evidence all agree. Refused previews never expose a bound route.

`SimulateNavigation` returns a receipt containing the exact typed target and refusal status. It reports `InspectOnly`, `RepairPerformed = false`, and `ProductActionExecuted = false`. The library never launches OS settings or apps and never runs commands, scripts, repairs, network calls, or file actions.

## Future integration contract

The intended adapter boundary is `IGuidedRecommendationAdapter<TSource>`. A future product integration should:

1. Accept an already-emitted recommendation from the existing engine.
2. Parse the code with `RecommendationCode.TryParse`.
3. Map the existing action and incident target to the typed `GuidedAction`, `GuidedRouteTarget`, and `IncidentId`.
4. Map upstream evidence quality to `Current`, `Stale`, `Partial`, or `Denied`.
5. Supply narrative fields that distinguish observed facts, unconfirmed inferred cause, possible benefit, impact, risk, and next step.
6. Implement `IGuidedRouteCapabilityProvider` from product state and return `Present`, `Unavailable`, or `Unknown`.
7. Call `Preview` before presenting navigation and `SimulateNavigation` only after the demo or future navigation layer is authorized.

The adapter must not invent routes or targets from freeform strings. Drive letters and incident IDs are bounded, validated types, and every route is constructed through the allowlisted factory methods above. Any real action remains behind the existing HostAgent product gates.

## Demo

Build and run the standalone WPF demo:

```powershell
dotnet restore tools/GuidedRecommendations.Demo/HostAgent.GuidedRecommendations.Demo.csproj
dotnet run --project tools/GuidedRecommendations.Demo/HostAgent.GuidedRecommendations.Demo.csproj --configuration Release
```

The demo provides Czech, English, and German text, keyboard-accessible lists and buttons, focus-visible selection, and scenarios for empty, partial, unknown, unavailable, mismatched, unsupported, stale, and denied cases. It uses only synthetic fixture identifiers: drive `Q`, drive `T`, and a fixed crash incident ID. It does not collect or display real machine information.

## Tests

Run the focused xUnit tests:

```powershell
dotnet test tests/HostAgent.GuidedRecommendations.Tests/HostAgent.GuidedRecommendations.Tests.csproj --configuration Release --no-restore
```

Coverage includes all known mappings, unknown and unsupported codes, exact target mismatches, missing routes, stale, partial, and denied evidence, unavailable and unknown route readiness, capability mismatches, simulated receipts, no mutation, and three-language catalog parity.

## Limitations

- This is a demonstration and integration contract, not a wired HostAgent feature.
- No existing recommendation detection, thresholds, product code, UI, solution, CI, or task status was modified.
- Route readiness comes from the fake provider in this scoped work.
- The demo only simulates navigation and never opens Windows settings or apps.
- A ready route means inspection is available; it does not prove a root cause or claim that a repair was performed.
- Actual changes require the existing HostAction authorization, confirmation, audit, and safety gates.
