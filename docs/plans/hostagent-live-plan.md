# HostAgent product roadmap and milestones

**Status snapshot:** 11 December 2026
**Source snapshot:** `main` `3b6e519e2a2117f212b2ed764cbc7662268ad78b` / tree `248e909d5cf25ac4d86c8192e62def5f39bf1a35`

This roadmap summarizes shipped source and remaining product acceptance. Passing CI proves the checked source and automated scenarios; it does not prove that the same build is installed or running on a physical PC.

## Integrated on main

- Orbit is the only primary navigation, with a central overview and eight topic areas. Topic pages and their supported routes are integrated; per-topic usability remains part of each follow-up slice.
- Desktop diagnostics cover CPU, memory, disks, network, processes and services, hardware inventory, and security/system posture using the collectors and evidence available to the product. Unknown, stale, denied, partial, and unavailable inputs must remain distinct from a healthy zero.
- RAM, storage, network, and incident details connect available measurements to their source and time. Disk cleanup opens the existing scoped, read-only preview flow; a preview is not a cleanup action.
- Network rates are local received/sent traffic per adapter. They are not summed across adapters and do not measure Internet capacity. Disk history is host-level where it is not reliably attributable to a volume. GPU inventory does not imply live GPU telemetry.
- Service recovery now separates the accepted action from a later, target-bound state observation. A requested service state is not proof that the original incident cause was fixed.
- Windows Error Reporting event 1001 is already collected, persisted, and used by bugcheck diagnostics. The product does not infer a faulty driver from the event alone.

## Current verification

- Exact `main` above passed post-merge Windows review [#228](https://github.com/Mina1399-web/PC-Agent/actions/runs/48674662555) and CodeQL [#134](https://github.com/Mina1399-web/PC-Agent/actions/runs/48674662697). The synthetic persisted WER EventID 1001 round-trip is covered and passed. Windows test artifact 16467294830 recorded Core 126/126, Infrastructure 629 passed / 0 failed / one named privilege-UX test not executed, and Desktop 167/167. These checks do not prove a live WER diagnosis or identify a faulty driver.
- These runs validate source and automated tests. The generated preview is unsigned and its README restricts it to the DEV environment; it is not an approved MINAPC deployment package.
- The visible MINAPC installation was last verified as version 1.2.18, not this `main` build. Exact-main native Orbit acceptance therefore remains open; an older screenshot is not evidence for the current shell.
- No active network probe, cleanup/quarantine, service change, policy change, install, or release is implied by these checks.

## Ordered product milestones

1. **Complete diagnostic coverage.** The stored WER 1001 evidence round-trip is now covered by `hostagent-2rs.10`. Continue the evidence-based inventory of supported and missing capabilities; the next bounded gap is persisted SCM 7031/7034 evidence in `hostagent-2rs.12`. Add no speculative sensor or collector.
2. **Improve accuracy and trust.** For each source, expose target, sample time, freshness, completeness, and a plain-language reason when data is missing or limited. Reject stale, future, mismatched, or incomplete data as current evidence.
3. **Connect diagnosis to safe resolution.** Where an existing typed operation supports it, show the observed condition, affected target, likely cause and confidence, practical impact, and one safe next step. Keep action, cancellation/failure, and independent post-action verification distinct. Never claim resolution without a fresh, authoritative readback.
4. **Finish Orbit usability continuously.** Keep navigation and topic actions understandable to nontechnical users as diagnostic capability grows. Put technical counters, IDs, and logs in expandable details. Do not trigger probes or maintenance just by opening a page. Offer one-click repair only where the existing typed action is safe, scoped, and followed by verification.

## Open acceptance and safety boundaries

- `hostagent-2rs.12`: deterministic SCM EventID 7031/7034 persistence and retrieval through the existing incident evidence path; synthetic fixtures only. No live service recovery is implied.
- `hostagent-2rs.6`: the per-adapter reader and Orbit wiring are integrated, but passive live-rate behavior on MINAPC has not been accepted. Do not run probes or claim Internet speed.
- `hostagent-2rs.9`: source and hosted CI for target-bound service-state readback are integrated. Physical action testing is separate; service start/stop/restart requires exact authorization.
- `hostagent-6hb.12`: maintenance preview usability still needs exact-build acceptance. Do not use the unsigned DEV-only preview on MINAPC; do not perform cleanup or quarantine without specific authorization.
- `hostagent-6hb.13`: ADR rev7 accepts LocalSystem Helper as TCB at the design level. This does not authorize implementation or policy, service, ACL, registry, installer, or security changes. Exact MSI, journal, locking, compatibility, and risky rollback gates remain.
- Routine development and focused non-destructive checks use MINAPC with PowerShell 7 and exact source provenance. The DEV VM is reserved for risky, destructive, and fault-injection tests. Any system-changing action needs its own precise authorization and ordinary Windows consent.

## Source of truth

This is the concise product roadmap. `HostAgent-Coordination/LIVE_HOSTAGENT_PLAN.md` and Beads hold operational gates and detailed receipts. Historical `CURRENT_SCOPE.md` copies in old worktrees are not current scope and must remain untouched.
