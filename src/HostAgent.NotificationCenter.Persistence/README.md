# HostAgent Notification Center Persistence

This library contains the narrow persistence source contract for notification
preferences. It has a local file store implementation, but no production path
selection, initialization, service, dispatcher, credential accessor, network access, or IPC endpoint.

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

The library references `HostAgent.NotificationCenter` only. It is included in
`HostAgent.sln` and the standard hosted test workflow, but is not yet wired to
product settings or notification delivery.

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
no safety claims about uncooperative or malicious writers, and does not enforce
directory ownership or ACL policy.
