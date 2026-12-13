# ADR-2026-12-13: Active management boundary for HostAgent 1.2.20

Status: Product-direction proposal only; not implementation approval. Initial baseline: main `975f72ba93d0bf6afc99cd91915f59dccb60028a`, tree `744acfc334b1a454ce764e2fdfe233abeb1f3d9f`. Current source snapshot: main `9b357540ff57c8dba3198680151b5078d7d644b0`, tree `1e62ad234d93585da831633f2803e81e171a8e37`. Installed 1.2.19 remains the frozen reference and is not to receive corrective packages.

## Decision
HostAgent 1.2.20 product direction is active Windows management and repair for novice and advanced users. Implement each capability through a narrow typed Service/Helper operation, with target identity pinned and independently validated at the privileged boundary. Preserve current Windows security controls and actual OS permissions. The product must not bypass UAC, manufacture rights, offer arbitrary shell/command execution, silently fall back to weaker checks, or claim a repair from API acceptance alone.

Each operation defines: target and identity; minimum OS rights; reversibility/risk; policy gate; explicit approval requirement; timeout/cancellation/partial-result semantics; append-oriented audit receipt; rate/attempt/cooldown bounds; recovery; and authoritative post-state readback. UI distinguishes allowed, denied, UAC required, timed out, failed, partially completed, cancelled and verified. For non-technical users, show condition/cause confidence/impact/recommendation/action/result in plain language; technical evidence remains expandable.

Shadow and Read-only remain optional modes. Their authority, persistence, transition and migration continue to be governed by controlling ADR `hostagent-6hb.13` rev7 and approved amendments. Those documents remain design-only: implementation cannot proceed until Critical/Architecture close the exact journal durability, cross-process lock, MSI/rollback compatibility, Helper identity/ACL and write-path gates. This ADR does not override them.

Automatic resolution is opt-in per named known problem and specific typed repair, not a generic executor. Require fresh deterministic evidence, explicit user configuration, reversible action, cooldowns and maximum attempts, kill switch, durable audit and post-action verification. Unknown, stale, partial, denied, contradictory, destructive, security/firmware or incomplete evidence must not auto-act; failure or ambiguity escalates to the user.

## Consequences
Expose an existing operation only after mapping its actual handler and permission checks. Add new capabilities individually with threat model, fixtures, independent reviews and exact-host CI. Keep install, rollback, destructive operations and fault injection behind their current authorization; use DEV VM for risky tests. MinaPC is used for ordinary practical acceptance only after the approved 1.2.20 package and exact installed payload provenance. 1.2.20 release requires package integrity, full relevant regression, independent QA/Critical, CodeQL, DEV VM risk tests and approved MinaPC acceptance.

## Review questions
Architecture and Critical must map each requested area to implemented or missing typed capabilities; confirm least privilege, service/helper trust, ACL and identity; define approval/receipt/readback contracts; close 6hb.13 technical gates; review opt-in automation risk and recovery. Material security-model changes or new risky system actions still require specific owner authorization.

## Clarifications required by Critical review

- Opt-in automation means per-rule explicit user configuration naming the condition, exact target, typed operation, excluded states, maximum attempts and recovery path. Preview/approval is required according to risk. This ADR does not make Confirmation the default or silently change persisted modes.
- Audit evidence is durable and tamper-resistant within the approved local trust boundary and includes a correlation/request ID, initiator/approver, policy generation, exact target, operation, decision, OS API acceptance/result, timestamps, and independent post-action readback. A generic log line is insufficient.
- “Reversible” is allowed only when the operation has an implemented and tested recovery contract with target identity and failure semantics. Otherwise it is not eligible for automation.
- Risk classes: (a) read-only; (b) reversible user-scope low-impact; (c) reversible privileged; (d) destructive or security-sensitive. Each class maps to an explicit Windows rights set, approval, cancellation/indeterminate handling, audit and recovery requirement. Actual OS denial always wins.
- Shadow is an execution-policy mode; Read-only may also be a client/UI guard. Architecture must clarify their independent authority and deny precedence. Existing mode transitions remain governed by controlling ADR `hostagent-6hb.13` rev7 and its source-binding amendments, including rev13. No transition implementation is authorized until Critical closes the rev7 writer/journal, same-thread lock, exact MSI migration/rollback, Helper ACL/identity/write-path and DEV-VM fault-test gates.
- First expose reviewed manual typed operations one at a time with target pinning, per-risk approval, audit and post-state verification. Only after these contracts pass may opt-in automation be considered; no generic executor.

## Status amendment — exact current main, 2026-12-13

The source direction in this ADR is consistent with the owner order, but this amendment is not blanket approval of the broad requested capability set. Critical/Architecture approved the 6hb.13 rev7 technical proposal and owner accepted LocalSystem Helper as TCB; rev19 only corrects source binding/lineage. All implementation gates listed above remain open. No operating-mode/policy writer, generic executor, new privileged operation, automatic repair, install, or system mutation is approved by this status update. The 1.2.20 plan is refreshed at exact main 9b357540 and distinguishes existing typed capabilities from missing operations; service-recovery RequestId correlation is a bounded addition to existing StartService behavior, not an authorization change.

## Current-state amendment — 2026-12-13, exact main c8be3920

Current main is `c8be3920e79bf8feabfa88f013fa487e65007c2`, tree `f659f03cf33255c719b0f77f709dca5abe2666ed`. PR #97 integrated transient RequestId correlation for the existing StartService recovery flow after exact source, QA, Critical and hosted CI approval. This does not change policy authority, Helper operation scope, access controls, or incident lifecycle; correlation is Desktop-local and is not backed by a durable Helper journal. Post-merge Windows/CodeQL were still running at this checkpoint.

This source/status amendment does not alter the controlling 6hb.13 technical proposal (rev7) or grant implementation/system-action approval. Journal durability, lock lifetime through API acceptance, actual MSI sequencing/rollback compatibility, Helper identity/ACL/write-path verification and DEV-VM fault/recovery tests remain required before any mode or policy writer implementation. No 1.2.20 installation or runtime acceptance is claimed.

## Current status amendment — exact main 21bd6c40 (2026-12-13)

Current main is `21bd6c40c48a51b9f60204cd46d48058a957e102`, tree `73da30cae654c6ed08501b55a50ec0736a27b183`; this supersedes older source pointers in earlier amendments. PR #99 adds an explicit user-click Startup Settings handoff and does not expand the privileged Helper operation set or authorize registry writes. The exact current source inventory is recorded by `hostagent-6hb.13` ADR rev22, SHA-256 `495143CB2355AF7039678EB36A02C14EB94A72A983304D9C56B565E514306D73`; Architecture and Critical approved rev22 as a source-binding/status amendment only. Rev7 remains the controlling technical proposal. Gate 1's writer discovery is documented, but the authenticated Service coordinator is absent; the runtime ProgramData ACL, generated MSI/ICE and rollback matrix, journal/mutex recovery tests, and DEV-VM fault tests remain open. No mode/policy implementation, installation, or system-action authorization is granted by this amendment.
