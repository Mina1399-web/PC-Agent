# HostAgent repository guidance

This repository builds HostAgent, a Windows-first C#/.NET 10 product. For the 1.2.20 program, use the following current execution policy.

## Current 1.2.20 workflow

- MINAPC is the approved environment for ordinary development, non-risky builds, focused tests, and practical acceptance. AGENTPC/DEV VM is reserved for risky or destructive tests, fault injection, rollback, and recovery scenarios.
- Before build or test, verify hostname, user, checkout, and exact source revision. Do not bypass UAC, Smart App Control, Code Integrity, or Windows access controls. Preserve production security posture.
- The owner authorizes routine Git work: branch, commit, push, and PR operations. Use focused changed-slice tests, exact-head Windows CI and CodeQL, and the normal QA review. Critical review is required for material security, privilege, data-integrity, privacy, or destructive-risk changes; do not make it a routine per-commit gate for ordinary UI or docs work.
- Do not require a separate source-bound receipt or repeat unchanged checks for every commit. Keep evidence proportional to the change, preserve valid focused results when source blobs are unchanged, and rerun only when a relevant source change or failure requires it.
- The unsigned beta is for internal use only and only after complete-product internal acceptance. Do not create a package or installer unless the owner explicitly requests that work. Stable public releases may use the approved SignPath process when its release-specific gates are complete; this does not authorize public beta distribution or signing-policy bypass.

## Risk and product boundaries

- Keep ordinary diagnostics read-only. Preserve explicit, exact confirmation for each supported system action and the existing typed allowlists, authenticated local IPC, audit, and recovery protections.
- Use the DEV VM only where the test itself is risky, destructive, fault-oriented, or validates rollback/recovery. Never use VM testing to justify changing the host's security settings.
- Update verification records only with work actually performed. Clearly distinguish source review, focused tests, hosted CI, package inspection, and runtime acceptance.
- Do not commit credentials, chat attachments, VM configuration, SDK caches, or build outputs.

## Historical and conditional guidance

The earlier V1/Task-4 and SignPath preparation sections in older revisions described AGENTPC as the ordinary build/test environment and discussed a future public signing route. Those statements are superseded for routine 1.2.20 work by the current policy above. Their technical safeguards remain relevant where applicable. SignPath is conditional stable-release guidance only; internal unsigned beta remains the 1.2.20 distribution scope unless the owner explicitly changes it.

Older plans, verification records, and environment IDs are historical evidence. Consult them for context, but follow current owner decisions, Beads, current source, and fresh exact-head evidence when they differ.
