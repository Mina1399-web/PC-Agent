# HostAgent product roadmap and milestones

**Status snapshot:** 11 December 2026
**Source snapshot:** `main` `1936bcc9dbda15d77816a25214d9280d4b92b4e1` / tree `7313f9a03559a0df986ab085103764faa0672864`

This roadmap summarizes shipped source and remaining product acceptance. Passing CI proves the checked source and automated scenarios; it does not prove that the same build is installed or running on a physical PC.

## Integrated on main

- Orbit is the only primary navigation, with a central overview and eight topic areas. Topic pages and their supported routes are integrated; per-topic usability remains part of each follow-up slice.
- Desktop diagnostics cover CPU, memory, disks, network, processes and services, hardware inventory, and security/system posture using the collectors and evidence available to the product. Unknown, stale, denied, partial, and unavailable inputs must remain distinct from a healthy zero.
- RAM, storage, network, and incident details connect available measurements to their source and time. Disk cleanup opens the existing scoped, read-only preview flow; a preview is not a cleanup action.
- Network rates are local received/sent traffic per adapter. They are not summed across adapters and do not measure Internet capacity. Disk history is host-level where it is not reliably attributable to a volume. GPU inventory does not imply live GPU telemetry.
- Service recovery now separates the accepted action from a later, target-bound state observation. A requested service state is not proof that the original incident cause was fixed.
- Windows Error Reporting event 1001 is already collected, persisted, and used by bugcheck diagnostics. The product does not infer a faulty driver from the event alone.

## Current verification

- The exact merged source above passed post-merge Windows review run [#226](https://github.com/Mina1399-web/PC-Agent/actions/runs/48667709101) and CodeQL [#132](https://github.com/Mina1399-web/PC-Agent/actions/runs/48667709100).
- These runs validate source and automated tests. The generated preview is unsigned and its README restricts it to the DEV environment; it is not an approved MINAPC deployment package.
- The visible MINAPC installation was last verified as version 1.2.18, not this `main` build. Exact-main native Orbit acceptance therefore remains open; an older screenshot is not evidence for the current shell.
- No active network probe, cleanup/quarantine, service change, policy change, install, or release is implied by these checks.

## Ordered product milestones

1. **Complete diagnostic coverage.** Close the deterministic stored WER-to-incident evidence round-trip gap tracked by `hostagent-2rs.10`. Continue the evidence-based inventory of supported and missing capabilities; add no speculative sensor or collector.
2. **Improve accuracy and trust.** For each source, expose target, sample time, freshness, completeness, and a plain-language reason when data is missing or limited. Reject stale, future, mismatched, or incomplete data as current evidence.
3. **Connect diagnosis to safe resolution.** Where an existing typed operation supports it, show the observed condition, affected target, likely cause and confidence, practical impact, and one safe next step. Keep action, cancellation/failure, and independent post-action verification distinct. Never claim resolution without a fresh, authoritative readback.
4. **Finish Orbit usability continuously.** Keep navigation and topic actions understandable to nontechnical users as diagnostic capability grows. Put technical counters, IDs, and logs in expandable details. Do not trigger probes or maintenance just by opening a page. Offer one-click repair only where the existing typed action is safe, scoped, and followed by verification.

## Open acceptance and safety boundaries

- `hostagent-2rs.10`: deterministic WER event 1001 persistence and retrieval through the existing incident evidence path; synthetic fixtures only.
- `hostagent-2rs.6`: the per-adapter reader and Orbit wiring are integrated, but passive live-rate behavior on MINAPC has not been accepted. Do not run probes or claim Internet speed.
- `hostagent-2rs.9`: source and hosted CI for target-bound service-state readback are integrated. Physical action testing is separate; service start/stop/restart requires exact authorization.
- `hostagent-6hb.12`: maintenance preview usability still needs exact-build acceptance. Do not use the unsigned DEV-only preview on MINAPC; do not perform cleanup or quarantine without specific authorization.
- `hostagent-6hb.13`: ADR rev7 accepts LocalSystem Helper as TCB at the design level. This does not authorize implementation or policy, service, ACL, registry, installer, or security changes. Exact MSI, journal, locking, compatibility, and risky rollback gates remain.
- Routine development and focused non-destructive checks use MINAPC with PowerShell 7 and exact source provenance. The DEV VM is reserved for risky, destructive, and fault-injection tests. Any system-changing action needs its own precise authorization and ordinary Windows consent.

## Source of truth

This is the concise product roadmap. `HostAgent-Coordination/LIVE_HOSTAGENT_PLAN.md` and Beads hold operational gates and detailed receipts. Historical `CURRENT_SCOPE.md` copies in old worktrees are not current scope and must remain untouched.
