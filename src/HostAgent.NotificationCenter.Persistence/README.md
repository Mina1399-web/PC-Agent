# HostAgent Notification Center Persistence

This library contains the narrow persistence source contract for notification
preferences. It has no production disk writer, configuration path, service,
dispatcher, credential accessor, network access, or IPC endpoint.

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
