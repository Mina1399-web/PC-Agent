# HostAgent Notification Center Persistence

This library contains the narrow persistence source contract for notification
preferences. It has a local file store and a current-user initialization path, but
no service, dispatcher, credential accessor, network access, delivery, or IPC endpoint.

The codec is strict, bounded, versioned, and preferences-only. Decoding rejects
overlength input, malformed JSON, duplicate or unknown properties, missing or null
properties, invalid enum mask names, unknown versions, and semantically invalid
preferences. Serialization is deterministic and rejects invalid preferences.

`INotificationPreferenceStore` is the injected storage boundary. It reads one exact,
ordinal-compared, bounded target ID and performs an atomic compare-and-swap only for
that exact target, its expected positive revision, and exact proposed bytes.
Implementations must make missing, corrupt, denied, uncertain, and unavailable states
distinct.

`NotificationPreferenceCoordinator` requires a fresh read, an explicitly confirmed target,
revision, and proposed bytes, and verifies an independent readback within two seconds
after CAS. It never
initializes missing state, dispatches, or silently recovers enabled preferences. Failed,
unknown, or unsafe loads and commits use `NotificationPreferences.DefaultOff` as the
effective value. Cancellation before CAS is a no-write failure; cancellation or an
exception at or after CAS requires independent readback. An uncertain CAS remains
uncertain even if old or proposed bytes are visible; one read cannot establish ownership or native settlement.

The library references `HostAgent.NotificationCenter` only. Product startup can
initialize and load per-user preferences, but outbound delivery remains simulation-only.

## Local file store contract

`LocalNotificationPreferenceFileStore` accepts exactly one validated target and one
preexisting, absolute, regular local file supplied by the caller. The directory and
file are trusted to be owned and controlled by that caller. The store never selects
a product path, creates or recovers the active preference file, or accepts an
arbitrary target path from later calls.

The on-disk envelope is bounded and strictly framed with a magic value, version,
exact ordinal target ID, positive revision, and codec-encoded bytes. Reads reject
missing, corrupt, target-mismatched, invalid-revision, and oversized files. CAS
validates the fixed target, expected revision, and proposed codec bytes before
writing.

Cooperating instances and processes in the same Windows session, all using the same canonical path (no aliases, hard links or alternate names), are serialized by a fixed named mutex derived
from the exact local file path, with a bounded wait (maximum 30 seconds) and cancellation. Local synchronous filesystem I/O runs on a worker; cancellation is checked between stages and cannot interrupt a native filesystem call. Production cross-session/path/ownership binding requires separate review. The store
writes only its own same-directory temporary file, flushes it, and atomically
replaces the preexisting file. Conflicts and precommit failures preserve the old
file; ambiguous replacement failures remain uncertain. Only the store-owned
temporary file is cleaned.

The caller must independently read back committed state. The local file store makes
no safety claims about uncooperative or malicious writers; its standalone public constructor does not enforce
directory ownership or ACL policy.

## Current-user initialization contract

`LocalNotificationPreferenceStoreInitializer.ForCurrentUser` uses the Windows
current-user identity, `%LOCALAPPDATA%`, one exact
`hostagent.desktop/current-user` target, and one canonical
`HostAgent.NotificationCenter\notification-preferences.store` regular local file.
The directory is a fixed-drive local directory and is checked for a non-reparse
path. The file name is bounded and restricted to a simple non-reserved local name.
Missing state is initialized with revision 1 and `NotificationPreferences.DefaultOff`;
no channel is auto-enabled and startup never saves changes.

Creation uses Win32 `CreateFileW` with `CREATE_NEW`, no sharing, write-through, and
the existing codec/framing envelope. The new file receives an explicit
security descriptor owned by the current user. `CREATE_NEW` never overwrites an
existing file. The exact envelope is read back before initialization is reported
successful. Existing files are accepted only when the path is regular, non-reparse,
owned by the current user, has no untrusted write ACL entries, and decodes to the
exact target with a positive revision and existing framing. Corrupt, wrong-target,
untrusted, denied, unavailable, timed-out, and cancelled initialization results are
distinct non-successes and preserve the file bytes.

For profile compatibility, non-owner write access is limited to the well-known
LocalSystem and Builtin Administrators principals. Ownership must remain the current
user. Any other writable principal, reparse point, alias, hard link, device path, or
unknown file is rejected.

### Initialization and trust limitations

The initialization mutex and store mutex are `Local\` named mutexes, so they
coordinate cooperating writers in the same Windows session only. They do not
coordinate another session or an uncooperative process.

Path validation and ACL checks are point-in-time checks. A process already running
as the same user can race path or ACL changes before the create/open boundary; the
Windows user boundary does not isolate one process from another process of that user.
A privileged LocalSystem or Builtin Administrators writer can also replace the
directory or file. The owner checks do not bind the file to a specific process,
package identity, or code-integrity level, and no such claim is made.

Exclusive `CREATE_NEW` and the explicit security descriptor establish the file
ownership boundary at creation, but cannot eliminate those same-user and privileged
TOCTOU races. The production-bound store additionally rechecks the owner, parent and leaf ACLs,
regular-path and single-link conditions under the store mutex on each read and
before CAS replacement; all reads still use bounded validation and exact
target/revision/byte framing. This is source-level initialization only;
cross-session binding and stronger process identity require independent
Architecture/Critical review.
