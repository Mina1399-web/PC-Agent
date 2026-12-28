# Incident Report Center

This module builds a deterministic, privacy-minimized incident preview from typed synthetic incident and evidence fields. It is intentionally standalone and does not replace or extend the existing format-1 incident export.

## Scope

- Builds an in-memory human-readable summary and exact JSON preview.
- Includes only typed, allowlisted fields.
- Omits raw incident identifiers, correlation keys, machine and user names, raw descriptions, arbitrary JSON, arbitrary paths, and raw evidence messages.
- Enforces evidence count, untrusted input size, timestamp, and numeric-value bounds.
- Reports explicit finite confidence, coverage, and freshness states.
- Does not infer a cause from an application close or exit.
- Does not write files or expose a serializer for existing format-1 exports.

## Preview format

The preview uses `incident-report-center-preview-2`, distinct from the existing format-1 export. The JSON preview contains only typed incident and evidence fields, explicit privacy metadata, and a synthetic preview-only destination.

## Integration boundary

Future integration should pass a typed `IncidentReportSource` and call `IncidentReportPreviewBuilder.Build`. The preview must remain in memory until explicit user confirmation. Confirmed or cancelled outcomes are simulated and must not claim a file was saved.

## Exact in-memory export consent

`IncidentExportConsentCoordinator` prepares only a canonical preview-2 from typed input. Render the frozen `Display.JsonPreview` and disclosure fields; obtain affirmative consent for that specific preparation and separately displayed destination before calling `GrantConsent` and `Confirm`. The destination identity must be a non-secret, opaque, unique token supplied by the future destination resolver, not a path or filesystem identity proof. Replace or cancel the pending preparation on every selection, language, content or destination change; rejected confirmations do not save anything. Confirmation returns exactly the frozen bytes and expiration, not a write receipt. A caller must enforce selection freshness and bind the actual destination at write time; this in-process contract is not a security boundary against a hostile process or caller. No I/O, file creation, clipboard, delivery or existing format-1 export is added. Real export requires separate reviewed destination and write/readback gates.
