# HostAgent repository guidance

HostAgent is a Windows-first C#/.NET 10 product. This is the current product-workflow policy. Prior dated plans and earlier guidance are historical evidence, not additional active procedural rules. Current owner instructions and actual tool, OS, sandbox, repository and safety boundaries remain authoritative.

## Delivery
- Default GO for routine approved implementation, ordinary Git branch/commit/push/PR operations and standard CI. A HOLD requires a concrete technical, access or safety blocker. Continue independent work while blocked.
- Complete coherent functional areas end to end (backend, UI, integration and relevant tests). Reuse existing code and valid evidence. Distinguish implemented features from runtime acceptance still outstanding. Prioritize active management/mode coordination, maintenance, safe repair automation, missing diagnostics, notifications, then UX/performance/stability and final acceptance.
- Use existing roles and isolated, non-overlapping worktrees; do not overwrite another developer's work or create new threads/models without an owner instruction. Leader stays active while assigned threads work, uses useful independent work or event-based waiting, then integrates and assigns the next task. Avoid polling, duplicate analysis and paperwork.
- Architecture consults on complex contracts; Critical reviews material security, privilege, privacy, integrity and destructive risks. QA checks completed functional changes proportionately. Routine UI/docs/diagnostics do not require Critical approval. No per-commit receipt, hash or repeated check absent a concrete reason. Retain relevant focused tests, Windows CI and CodeQL for integration.

## Environment and protection
- MINAPC for ordinary development, non-risky builds/tests and non-invasive practical verification. Verify environment and source before actions. AGENTPC/DEV VM for risky/destructive/fault/rollback/recovery tests with scoped recoverable fixtures.
- Preserve OS access controls, UAC, Smart App Control, Code Integrity, sandbox boundaries, authenticated IPC, typed operations and allowlists, explicit user confirmation where required, audit, data protection and recovery. Live privileged/system changes require appropriate authorization. Routine source implementation is not authorization for live execution.
- Preserve existing valid test results; report actual results only, distinguish source review, tests, CI and runtime acceptance. Use Beads for task status, succinct meaningful handoffs, and completed functional outcomes.
- Do not commit credentials, private coordination records, chat attachments, VM configuration, SDK caches or build outputs.
- No new package or installer without explicit owner request. Complete internal functional acceptance before any external beta; distribution and SignPath signing require their respective owner and release gates.
