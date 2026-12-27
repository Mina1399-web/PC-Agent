# Guided Recommendations Dashboard Adapter

Pure, read-only adapter from the existing Core `DashboardSnapshot` and `RecommendationEngine` output into the typed `HostAgent.GuidedRecommendations` contract. It does not detect conditions, change thresholds, call IPC or hardware APIs, navigate, or execute product actions.

## Mappings

| Engine code | Guided action | Typed target | Route |
|---|---|---|---|
| `sustained_cpu` | `Startup` | `StartupRouteTarget.Instance` | `GuidedRoute.Startup()` |
| `sustained_memory` | `Apps` | `AppsRouteTarget.Instance` | `GuidedRoute.Apps()` |
| `disk_space:<drive>` | `Storage` | `StorageRouteTarget(drive)` | `GuidedRoute.Storage(drive)` |
| `analyze_crash` | `Investigate` | `InvestigateRouteTarget(incident)` | `GuidedRoute.Investigate(incident)` |

Narrative fields come from the fixed Czech, English, and German `GuidedRecommendationLocalizer` catalog; engine freeform narrative is ignored.

## Fail-closed rules

An item is emitted only when the snapshot is fresh and not degraded and code, engine action, typed target, and matching snapshot evidence agree. CPU/memory revalidate complete fresh `DataState` plus the engine's sustained 90-100 percent, five-sample, four-minute, 90-second-gap evidence. Disk requires complete fresh disk state and exactly one canonical matching disk with valid bytes, fresh timestamp, and `LowSpaceStatus == true`. Crash requires exactly one matching unresolved incident in a known active lifecycle state, with a known bugcheck classification within 24 hours. The batch is bounded to 10 engine items, 512 samples and 128 disks/incidents per evidence collection. Any duplicate canonical engine code is rejected even if the second item has invalid evidence. Capability lookup errors return Unknown.

Unknown or malformed codes, stale/partial/denied/missing state, action or target mismatches, duplicate evidence, and duplicate engine codes are rejected. `TryAdapt` returns `null`; single-item `Adapt` returns a route-less `Unsupported` recommendation with `GuidedAction.None`; batch `Adapt` omits rejected items.

Route availability comes only from an explicitly supplied capability provider whose route exactly matches the typed route. Missing providers, null capabilities, and mismatched routes report `RouteAvailability.Unknown`; availability is never inferred from the snapshot. No preview/navigation execution is called. This standalone project is not wired into the desktop UI, solution, or CI in this scoped change. Tests are in `tests/HostAgent.GuidedRecommendations.Dashboard.Tests`.
