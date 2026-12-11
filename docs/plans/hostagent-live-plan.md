# HostAgent product roadmap and milestones

**Status snapshot:** 10 December 2026
**Source snapshot:** `main` baseline `6cb729dc242eeb47d73ba340f5aedac889a4a174` / tree `f50d1f0d772ac0e4b739a0910d9161abd95b5319`; current work is the unmerged `hostagent-2rs.15` candidate based on this exact snapshot.

This roadmap summarizes shipped source and remaining product acceptance. Passing CI proves the checked source and automated scenarios; it does not prove that the same build is installed or running on a physical PC.

## Integrated on main

- Orbit is the only primary navigation, with a central overview and eight topic areas. Topic pages and their supported routes are integrated; per-topic usability remains part of each follow-up slice.
- Desktop diagnostics cover CPU, memory, disks, network, processes and services, hardware inventory, and security/system posture using the collectors and evidence available to the product. Unknown, stale, denied, partial, and unavailable inputs must remain distinct from a healthy zero.
- RAM, storage, network, and incident details connect available measurements to their source and time. Disk cleanup opens the existing scoped, read-only preview flow; a preview is not a cleanup action.
- Network rates are local received/sent traffic per adapter. They are not summed across adapters and do not measure Internet capacity. Disk history is host-level where it is not reliably attributable to a volume. GPU inventory does not imply live GPU telemetry.
- Service recovery now separates the accepted action from a later, target-bound state observation. A requested service state is not proof that the original incident cause was fixed.
- Windows Error Reporting event 1001 is already collected, persisted, and used by bugcheck diagnostics. The product does not infer a faulty driver from the event alone.
- Microsoft Defender status already comes from one passive WMI reader/cache. The current `.15` candidate connects that snapshot to a stable incident only when the sample is fresh, the service is enabled, mode is active, and at least one protection flag is explicitly false. The existing cache represents this negative evidence as `partial` with reason `protection_not_enabled`; unrelated partial/unknown states remain non-diagnostic. This does not assess other antivirus software or change security settings.

## Current verification

- Exact baseline `main` above passed post-merge Windows review [PR #72 run 48713722045](https://github.com/Mina1399-web/PC-Agent/actions/runs/48713722045) and CodeQL [run 48713722059](https://github.com/Mina1399-web/PC-Agent/actions/runs/48713722059). The source-bound synthetic PnP incident evidence and earlier WER/SCM round-trips are covered. Test artifact 16487156872 recorded Core 135/135, Infrastructure 648 passed with one row-level non-admin CLI skip, and Desktop 183/183. This checks source and fixtures, not a live Defender reading or physical UI.
- These runs validate source and automated tests. The generated preview is unsigned and its README restricts it to the DEV environment; it is not an approved MINAPC deployment package.
- The visible MINAPC installation was last verified as version 1.2.18, not this `main` build. Exact-main native Orbit acceptance therefore remains open; an older screenshot is not evidence for the current shell.
- No active network probe, cleanup/quarantine, service change, policy change, install, or release is implied by these checks.

## Ordered product milestones

1. **Complete diagnostic coverage.** WER 1001, SCM 7031/7034, PnP evidence, per-adapter network rates and target-bound readbacks are already integrated; preserve their valid tests. The active bounded gap is `hostagent-2rs.15`: connect the existing cached Defender sample to incident evidence without a second reader or poller.
2. **Improve accuracy and trust.** For each source, expose target, sample time, freshness, completeness, and a plain-language reason when data is missing or limited. Reject stale, future, mismatched, or incomplete data as current evidence.
3. **Connect diagnosis to safe resolution.** Where an existing typed operation supports it, show the observed condition, affected target, likely cause and confidence, practical impact, and one safe next step. Keep action, cancellation/failure, and independent post-action verification distinct. Never claim resolution without a fresh, authoritative readback.
4. **Finish Orbit usability continuously.** Keep navigation and topic actions understandable to nontechnical users as diagnostic capability grows. Put technical counters, IDs, and logs in expandable details. Do not trigger probes or maintenance just by opening a page. Offer one-click repair only where the existing typed action is safe, scoped, and followed by verification.

## Open acceptance and safety boundaries

- `hostagent-2rs.15`: the source candidate and focused MINAPC checks are in progress. Automated fixtures are not a live Defender/WMI acceptance. Do not infer overall PC protection, launch Windows Security automatically, or change Defender settings.
- `hostagent-2rs.12`: deterministic SCM EventID 7031/7034 persistence and retrieval through the existing incident evidence path is integrated; synthetic fixtures only. No live service recovery is implied.
- `hostagent-2rs.6`: the per-adapter reader and Orbit wiring are integrated, but passive live-rate behavior on MINAPC has not been accepted. Do not run probes or claim Internet speed.
- `hostagent-2rs.9`: source and hosted CI for target-bound service-state readback are integrated. Physical action testing is separate; service start/stop/restart requires exact authorization.
- `hostagent-6hb.12`: maintenance preview usability still needs exact-build acceptance. Do not use the unsigned DEV-only preview on MINAPC; do not perform cleanup or quarantine without specific authorization.
- `hostagent-6hb.13`: ADR rev7 accepts LocalSystem Helper as TCB at the design level. This does not authorize implementation or policy, service, ACL, registry, installer, or security changes. Exact MSI, journal, locking, compatibility, and risky rollback gates remain.
- Routine development and focused non-destructive checks use MINAPC with PowerShell 7 and exact source provenance. The DEV VM is reserved for risky, destructive, and fault-injection tests. Any system-changing action needs its own precise authorization and ordinary Windows consent.

## Source of truth

This is the concise product roadmap. `HostAgent-Coordination/LIVE_HOSTAGENT_PLAN.md` and Beads hold operational gates and detailed receipts. Historical `CURRENT_SCOPE.md` copies in old worktrees are not current scope and must remain untouched.
