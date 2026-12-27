# HostAgent.IncidentReportCenter.Dashboard

Read-only, privacy-minimized adapter from `HostAgent.Core.Dashboard.ViewIncidentDetail` to `HostAgent.IncidentReportCenter.IncidentReportSource`.

- Requires an exact nonempty canonical N GUID matching `detail.Incident.Id`.
- Rejects truncated, null, malformed, unknown, pre-2020, future, reversed, or out-of-order incident timestamps and malformed or oversized (over 16) evidence. Historical incident classification is permitted; no freshness is inferred.
- Exact mapping: `disk_capacity` -> `DiskPressure`; `service_stopped`/`service_crash` -> `ServiceUnavailable`; `unexpected_shutdown_event` -> `UnexpectedShutdown`.
- Requires `probable_cause_estimate` for disk/service codes and `direct_observation` for shutdown; no prefix or other code matching.
- Emits `ReportConfidence.Low`, `ReportImpact.Unknown`, `RecommendedAction.None`, no evidence, and null untrusted fields.
- Never copies IDs, names, paths, raw text, JSON, scope strings, or event/dump data; never calls the builder or performs I/O.
- Classification only: omitted flattened evidence leaves coverage and freshness Unknown in the report builder. Timestamps are normalized to UTC, never invented.
