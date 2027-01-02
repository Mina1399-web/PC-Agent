# HostAgent 1.2.27 unsigned beta — tester guide

**This is a preparation guide, not a release notice. No beta is published by this file. This guide applies only to the public channel; internal 1.2.26 and DEV 1.2.20 are distinct local-only artifacts.** Use only a future official GitHub prerelease that explicitly identifies HostAgent 1.2.27 beta and provides the exact source commit, package SHA-256, manifest SHA-256 and test scope.

## Trust and Windows protections

This beta is unsigned and experimental. Windows may show an unknown-publisher warning or prevent it from running under Smart App Control, Defender, Code Integrity, UAC, organizational policy or another Windows control. Do not disable protections, add exclusions, change policy, use compatibility workarounds, or bypass a denial. Stop and report the screen shown by Windows. The installer uses the ordinary Windows Installer and UAC authorization flow; it does not grant rights silently. Before installation, the installer also requires the explicit `HOSTAGENT_INSTALL_ACK=YES` acknowledgement after the bundled privacy and system-change disclosure is read.

Do not install on a work-managed device or a machine whose owner has not approved the test. Do not use the beta for data recovery, security decisions, unattended repairs or production administration. Do not test service, policy, ACL, registry, firmware, destructive, cleanup/quarantine, rollback-fault or other system-wide scenarios on an everyday PC; those belong in the isolated developer VM.

## Verify and install

1. On the official prerelease page, confirm the title and badge say **HostAgent 1.2.27 beta — unsigned pre-release**. Confirm that the release lists tested, untested and known-limited areas.
2. Download both the package archive and its external receipt. Compare the archive SHA-256 with `zipSha256` in the receipt and compare the receipt SHA-256 with the value on the release page. Check that the receipt's version, source commit/tree, workflow run and manifest hash match the release page.
3. Before extracting, read this guide, `privacy.md`, the release notes and the bundled `README-FIRST.txt`. Do not use a 1.2.19 installer or a generic review/CI artifact as a substitute.
4. After hash verification and disclosure review, use only the verified `tools/Install-UnsignedBeta.ps1` wrapper with `-AcknowledgeBeta`, the exact extracted package, ZIP, external receipt and its published SHA-256. The final official release page will give the exact command and expected ordinary administrator/UAC prompts. Do not use direct MSI execution as a substitute: without an attested successful installer invocation the audited credential writer stays inactive. If Windows blocks the installer or shows an unexpected warning, cancel and report it; never bypass the block.
5. Confirm the official release page and installer identity say **1.2.27 beta — unsigned pre-release**. HostAgent itself may show only version `1.2.27`; that version string alone does not establish beta provenance. Do not uninstall and install an older pre-audit writer as a rollback. A supported recovery must preserve the protected audit chain. If the wrapper reports reboot pending, reboot normally and use only its verified completion mode from the same package; do not rerun MSI to manufacture activation.

### Supported install and recovery boundaries

A clean install requires independently verified absence of prior related MSI registration, HostAgent services, installed binaries and both retained policy roots. Do not remove any retained data just to satisfy the check. An activated `1.2.22` internal installation may move forward only to private `1.2.23`, and an activated private `1.2.23` installation may move forward only to private `1.2.24`, and an activated private `1.2.24` installation may move forward only to private `1.2.25`, and an activated private `1.2.25` installation may move forward only to private `1.2.26`, and an activated private `1.2.26` installation may move forward only to public `1.2.27` when the protected activation chain and current registered writer match. A known pre-audit internal `1.2.21` owner-only baseline requires its exact independently verified original package before migration; other versions, partial records, inaccessible evidence and downgrade requests are refused before MSI. Do not treat a refusal as authorization to run MSI directly or reset the audit database. Collect the error and contact the maintainer; recovery after activation requires a compatible newer verified writer preserving the existing audit.
## Safe volunteer test

- Start the app, confirm Czech language and inspect Orbit Center and each area listed as available in the release notes.
- Open details and verify that the affected target and data freshness are understandable. Unknown, stale, denied and partial data should not be presented as healthy or as zero.
- Try only read-only functions and reversible actions that the release notes explicitly mark safe. Read every confirmation. Do not approve an action you did not initiate.
- If you use an action, compare its confirmation with the actual target and record the result shown by HostAgent. A command accepted or a window opened is not proof that a repair succeeded.
- Note crashes, hangs, unexpected prompts, slow screens, high CPU/RAM, confusing Czech wording, incorrect localization, mismatches with Windows and actions whose result is unverified.
- Close the app normally. Do not repeatedly retry a failed or uncertain operation.

## Feedback and privacy

Use the [HostAgent beta feedback form](https://github.com/Mina1399-web/PC-Agent/issues/new?template=hostagent-beta-feedback.yml). Provide the app version, release commit, Windows version, shortest reproduction steps and exact visible result. Remove personal/device identifiers and share only a small redacted excerpt. Never attach passwords, access tokens, private keys, recovery keys, personal documents or full logs. The form asks whether a public follow-up is acceptable; do not put contact details in a public issue.

Do not report a suspected security vulnerability in a public issue. Use the repository's private vulnerability report only if GitHub confirms it is enabled. Otherwise wait for a verified private contact on the official release page. Feedback may be triaged without a response or fix.

## Removal and rollback

Use Windows Settings → Installed apps to remove HostAgent, or the exact rollback procedure published with the beta. Uninstallation requires ordinary Windows authorization and preserves the product's local configuration/data according to the privacy notice. Do not manually delete service files or edit registry, ACL or service configuration. If Windows refuses removal or reports a security issue, stop and request help through the release page.
