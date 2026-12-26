# HostAgent Device & Connectivity Center

Standalone module for read-only diagnostics and explicitly confirmed, readback-verified
control of Windows audio, Bluetooth, printers/scanners, monitors/wireless projection and
other peripherals. The module is independent of the rest of HostAgent and is not yet
integrated into `HostAgent.sln` or Orbit.

## Layout

- `src/HostAgent.DeviceControlCenter` - backend models, diagnostics, localization, providers,
  safe operation runner and service facade.
- `tests/HostAgent.DeviceControlCenter.Tests` - deterministic tests with simulated/fake
  providers (no live system writes).
- `tools/DeviceControlCenter.Demo` - standalone dark WPF demo in Czech, English and German.

The module targets `net10.0-windows10.0.19041.0`, uses WPF for the demo and adds no external
packages. It uses documented Windows APIs: WASAPI COM interfaces, WinRT
`DeviceInformation`/`Bluetooth`/`Radio`, `System.Printing` and `SetDefaultPrinterW`, WIA
read-only device metadata, `QueryDisplayConfig`, and SetupAPI/device property APIs.

## Build, test and run

Run from the repository root:

```powershell
dotnet build 'src\HostAgent.DeviceControlCenter\HostAgent.DeviceControlCenter.csproj' --configuration Release --nologo
dotnet build 'tools\DeviceControlCenter.Demo\DeviceControlCenter.Demo.csproj' --configuration Release --nologo
dotnet test 'tests\HostAgent.DeviceControlCenter.Tests\HostAgent.DeviceControlCenter.Tests.csproj' --configuration Release --nologo
.\tools\DeviceControlCenter.Demo\bin\Release\net10.0-windows10.0.19041.0\DeviceControlCenter.Demo.exe
```

The demo opens in **simulated mode** by default. In simulated mode all write actions are
blocked with `SimulationBlocked`; only explicit switching to live mode enables live reads
and live confirmed actions. The header marks the active mode. The demo exposes overview
plus five tabs (Audio, Bluetooth, Printers & scanners, Monitors & projection, Other
peripherals), search, status filters, expandable technical details, CS/EN/DE language
switching, refresh cancellation and a clearly displayed operation result.

## Integration contract

### Service facade

Namespace `HostAgent.DeviceControlCenter.Services`:

```csharp
public sealed class DeviceCenterService
{
    public DeviceCenterService(
        IAudioProvider audio,
        IBluetoothProvider bluetooth,
        IPrinterProvider printers,
        IMonitorProvider monitors,
        IPeripheralProvider peripherals,
        TimeProvider? clock = null);

    public IAudioProvider Audio { get; }
    public IBluetoothProvider Bluetooth { get; }
    public IPrinterProvider Printers { get; }
    public IMonitorProvider Monitors { get; }
    public IPeripheralProvider Peripherals { get; }
    public bool IsSimulated { get; }

    public static DeviceCenterService CreateSimulated(TimeProvider? clock = null);
    public static DeviceCenterService CreateLive(
        ISystemLauncher? launcher = null,
        TimeProvider? clock = null,
        IUiDispatcher? uiDispatcher = null);

    public Task<DeviceCenterSnapshot> GetSnapshotAsync(
        CancellationToken cancellationToken = default);
}
```

`CreateLive` wires the `Windows*Provider` implementations; `CreateSimulated` wires the
`Simulated*Provider` implementations. Inject a custom `ISystemLauncher` if Orbit owns the
system-dialog launching policy. `IUiDispatcher` (`Providers/UiDispatch.cs`) is used for
operations that must run in a UI context, specifically the Bluetooth
`Radio.RequestAccessAsync()` consent prompt. The WPF demo injects a dispatcher adapter;
hosts that do not pass one fall back to a `SynchronizationContext` captured when the live
service is created (`SynchronizationContextUiDispatcher`). `InlineUiDispatcher` is provided
for deterministic tests. Provider failures are isolated into the returned snapshot as
`IssueProviderFailed`/`IssueAccessDenied`; cancellation propagates as
`OperationCanceledException`.

`GetSnapshotAsync` returns one `DeviceCenterSnapshot` containing `Audio`, `Bluetooth`,
`Printers`, `Monitors`, `Peripherals`, `Overview` and `MeasuredAt`. It performs reads only;
opening or refreshing the center must not change system state. Callers should discard a
snapshot if a newer refresh or a different service instance superseded it.

### Provider interfaces

Defined in `Providers/ProviderContracts.cs`:

- `IAudioProvider`: read snapshot; endpoint volume/mute; session volume/mute; default
  endpoint dialog; open Sound settings.
- `IBluetoothProvider`: read snapshot; radio on/off; pair; connect/disconnect dialog;
  remove/unpair; open Bluetooth settings.
- `IPrinterProvider`: read snapshot; default printer; pause/resume/cancel job; open queue;
  open printer settings.
- `IMonitorProvider`: read snapshot; open display settings, display switch, projection
  settings.
- `IPeripheralProvider`: read snapshot; open device settings.

Every write method accepts the exact stable target ID and its `expectedFingerprint`
(printer job methods use `expectedJobFingerprint`) and returns `OperationResult`.
Confirmation-required actions also take `bool confirmed`; callers must collect explicit
user confirmation before setting it to `true`.

### Identity and fingerprints

Every `DeviceRecord` carries `Identity` (`DeviceIdentity(Kind, StableId, ContainerId?)`),
`IdentityFingerprint`, `MeasuredAt`, `Source`, `Status`, `LimitationCode` and `Issues`.
Missing data is represented as `null`/`Unknown`/`Partial` with a limitation or issue, never
as zero or a healthy state.

Stable identifiers and fingerprints used by live providers:

| Section | Stable ID | Fingerprint |
| --- | --- | --- |
| Audio endpoint | WASAPI endpoint ID | `{endpointId} \| {friendlyName}` |
| Audio session | endpoint ID + session instance ID | `{endpointId} \| {sessionInstanceId} \| {processId}` |
| Bluetooth adapter | `bt-radio:{DeviceInformation.Id}` | `{stableId} \| {radioName}` |
| Bluetooth device | `DeviceInformation.Id` | `{stableId} \| {normalizedAddress}` |
| Printer | queue `FullName` | `{FullName} \| {portName}` |
| Printer job | printer + job ID | `{FullName} \| {jobId} \| {utcFileTimeTicks} \| {SHA256(uppercase submitter)}` |
| Scanner | WIA `DeviceID` | `{DeviceID} \| {displayName}` |
| Monitor | target device path or adapter/target ID | `{stableId} \| {gdiName} \| {connection}` |
| Peripheral | `container:{ContainerId}` when reliable, otherwise `instance:{InstanceId}` | stable ID + instance + presence + problem + driver version |

Raw job submitters are not exposed in UI models. Audio `SessionId` is diagnostic only and
must never be used as session identity; audio session instance ID is required for writes.

### Safe write model

All writes go through `Services/OperationRunner.cs` with an `OperationGuard`:

```csharp
new OperationGuard(
    actionCode,
    targetId,
    expectedFingerprint,
    isSimulated,
    requiresConfirmation,
    confirmed,
    clock);
```

Enforced semantics:

1. Simulated providers reject writes with `SimulationBlocked`.
2. Confirmation-required actions without confirmation return `ConfirmationRequired`.
3. A fresh pre-write snapshot is read and the target is located by exact stable identity.
4. If the expected or current fingerprint is missing/blank or different, the write is
   rejected with `StaleIdentity` (`ErrIdentityMismatch`). Ambiguous/incomplete identity is
   rejected before any write.
5. The write revalidates the exact identity against the live API. `Accepted` means only
   that the request was accepted (or a system dialog opened), not that the final state was
   reached.
6. After an accepted write, an independent readback runs with its own timeout token even if
   the caller cancels. A matching readback returns `Confirmed`; after caller cancellation
   the detail is `write_confirmed_after_cancel`.
7. Cancellation, timeout, API error or disconnect after an accepted write returns
   `Cancelled`/`Failed`/`ReadbackFailed` with `SystemMayHaveChanged = true` and an explicit
   `unverified`/uncertain detail where the state could not be proven. A timeout or failed
   readback is never reported as a confirmed success. Cancellation before any write is
   reported as `Cancelled` without `SystemMayHaveChanged` and without a readback.
8. UI callers must render `SystemMayHaveChanged` and trigger a fresh read; they must not
   treat `Accepted`, a partial list or `Completed`/`Printed` as confirmed cancellation.
   A cancelled operation with `SystemMayHaveChanged = true` must refresh the actual state
   while preserving the uncertain-result warning; cancellation before a write must not
   refresh or claim success. The demo applies this through
   `DeviceCenterViewLogic.RequiresRefreshAfterOperation` and
   `DeviceCenterViewLogic.DescribeOperationResult`.

No automatic system changes, registry hacks, undocumented COM interfaces, privilege
elevation, network scanning, telemetry upload or private document/application names are
used.

## Section behavior and limits

### Audio

- Enumerates playback and capture endpoints with WASAPI `MMDevice`,
  `IAudioEndpointVolume`, `IAudioSessionManager2`, `IAudioSessionEnumerator`,
  `IAudioSessionControl2` and `ISimpleAudioVolume`. All COM collections, enumerators,
  endpoints, property stores, managers and controls are released on the calling thread.
- Reports endpoint kind/state/roles/default flags, volume/mute, active application
  sessions, shared-session state and diagnostics for muted default endpoints, unavailable
  audio service, missing default output and missing mixer.
- Session writes require a unique `SessionInstanceId` and matching session fingerprint;
  duplicate instance IDs or missing instance IDs are not writable and never fall back to
  non-unique session IDs. Session expiry/disappearance during an operation is detected.
- Default output change is not performed directly; after confirmation the documented
  Windows Sound Settings dialog is opened. The result is `Accepted`/dialog opened, not a
  confirmed default-device change.
- No audio recording, capture, loopback or microphone activation is implemented.

### Bluetooth

- Reads adapters from documented `DeviceInformation.FindAllAsync(Radio.GetDeviceSelector())`
  plus `Radio.FromIdAsync`; adapters are identified by `DeviceInformation.Id`, never by
  display name or `GetDefaultAsync`. Two identically named radios remain distinct; an
  ambiguous adapter is rejected.
- Enumerates Classic devices and paired BLE devices (`GetDeviceSelectorFromPairingState(true)`),
  with requested AEP properties. No environment scanning, automatic pairing, automatic
  connection or automatic unpairing occurs. BLE unpaired advertising devices are
  intentionally not listed.
- Reports paired/connected/disconnected/unknown state, category, BLE flag and battery only
  when Windows supplies a valid `System.Devices.BatteryLife` value. Adapter address is not
  invented (`adapter_address_unavailable`). Incomplete/truncated enumeration is marked
  with `AdaptersComplete`/`DevicesComplete` and a limitation.
- Radio on/off is an explicit confirmed action. Adapter identity and the user confirmation
  are verified before any permission request. `Radio.RequestAccessAsync()` is invoked
  asynchronously through the injected `IUiDispatcher` (never inside `Task.Run`), so the
  system consent prompt runs in a UI context; only after access is granted is
  `Radio.SetStateAsync` called, followed by independent readback. Denied access, cancelled
  permission or cancellation before `SetStateAsync` never changes the radio and does not set
  `SystemMayHaveChanged`; a cancellation or API error after `SetStateAsync` is attempted is
  preserved as uncertain (`SystemMayHaveChanged = true`). Pair uses `PairAsync`, remove uses
  `UnpairAsync`; system consent/pairing UI is respected, and connect/disconnect opens the
  system Bluetooth settings dialog. Pair/unpair resolution, identity and confirmation checks
  are pre-dispatch and fail closed without `SystemMayHaveChanged`; cancellation before native
  dispatch is reported as `Cancelled` without readback. A pairing/unpairing exception or
  cancellation after native dispatch is uncertain (`SystemMayHaveChanged = true`) and runs
  the bounded independent readback, so it is confirmed only when readback matches and is
  otherwise reported as `ReadbackFailed`/unverified. While a native pair/unpair task is
  still pending for a device, another operation for the same device is rejected with
  `ErrOperationPending` instead of running concurrently or waiting on the UI; the pending
  state is held across caller cancellation and released when the native task completes.
  Removal is confirmed only after complete enumeration shows the device gone/unpaired and no
  paired device with the same normalized address remains.

### Printers and scanners

- Uses `System.Printing` to list installed queues, default printer, availability/status,
  port/driver metadata, job count and supplies when the driver provides them. A queue that
  is installed but not actually available is shown as queue-only/offline/error rather than
  available.
- Default printer change validates the queue identity/fingerprint before calling
  `SetDefaultPrinterW` and verifies the result by readback.
- Job pause/resume/cancel requires a complete queue job list and verifies printer
  identity, job ID, unique ownership, submission time and job fingerprint both before the
  write and during readback. Recycled job IDs or incomplete proof are rejected. Cancel is
  confirmed only when a complete list proves the job disappeared; absence from a partial
  list and `Completed`/`Printed` state are not cancellation confirmation. No automatic
  queue clearing or test prints are performed.
- Scanners are read via WIA `DeviceManager` using `DeviceInfo.DeviceID` and
  `DeviceInfo.Properties` (`WIA_DIP_DEV_NAME` = 7, `WIA_DIP_DEV_DESC` = 4); no fabricated
  IDs or document acquisition is performed. Document contents and private document names
  are never read or exposed. All owned WIA COM objects - manager, `DeviceInfos` collection,
  enumerator, individual `DeviceInfo` items, their `Properties` collections and property
  objects/values - are released deterministically in `finally` blocks, including on error
  and cancellation; enumerator wrappers are disposed. Scanner identification remains
  `WIA DeviceID` + `Properties` and access remains read-only.

### Monitors and wireless projection

- Reads active paths with `QueryDisplayConfig` and related documented APIs, reporting
  connection technology, resolution, refresh rate, primary monitor, active state and
  topology when verifiable.
- `DISPLAYCONFIG_VIDEO_OUTPUT_TECHNOLOGY` values follow the Windows SDK. Embedded
  `LVDS`/eDP/UDI-embedded/internal outputs map to `Internal`; `INDIRECT_WIRED` and
  `INDIRECT_VIRTUAL` map to `Indirect` (never `WirelessDock`); Miracast is the projection
  target; DisplayPort-over-USB tunnel maps to `Usb`. Unknown/other/legacy values are not
  asserted as external.
- Physical displays are distinct from active projection targets and indirect displays.
  Wireless projection support is reported only from verifiable Wi-Fi/active Miracast
  evidence, otherwise `Unknown`. Remote sessions protect display/projection actions.
- No automatic monitor power-off, switching or resolution change is performed. Display
  settings, Win+P display switch and projection settings are opened through documented
  system dialogs.

### Other peripherals

- Uses SetupAPI present and all-class enumeration, device registry/DEVPKEY properties,
  reliable `ContainerId` deduplication and driver metadata (`DriverDate` uses
  `DEVPROP_TYPE_FILETIME` = `0x10`). Duplicate interfaces of one device are correlated
  only by reliable identity/container ID.
- Distinguishes currently present devices from historical records and driver-only entries;
  reports device problems and connection type. No automatic uninstall, disable, driver
  install, camera activation or microphone activation is performed; only system device
  settings can be opened.

## Localization

`DeviceCenterLocalization` supports `cs-CZ`, `en` and `de` (normalized by
`DeviceCenterLocalization.Languages`). UI labels, statuses, severities, operation outcomes,
error codes and limitations are localized; unknown codes are displayed as their code.
New codes must be added to all three languages.

## Verification status

Targeted independent-review fix verification on 2026-12-26 in this workspace:

- Backend Release build: 0 warnings, 0 errors.
- WPF demo Release build: 0 warnings, 0 errors.
- Deterministic suite: 160/160 passed in Release (112 facts and 48 theory cases, executed
  in-process from the compiled xunit test assembly because VSTest testhost IPC was
  unavailable in the sandbox; all writes, failures, ambiguity, partial enumeration,
  cancellation and readback scenarios run against simulated/fake providers). New targeted
  tests cover asynchronous UI-dispatched Bluetooth access requests, denied access with no
  radio change, confirmation and identity checks, ambiguous radio enumeration, cancellation
  before/after `SetStateAsync`, cancelled operations with and without `SystemMayHaveChanged`,
  pairing/unpairing exceptions after native invocation, cancellation before and after native
  dispatch, same-target pending rejection with completion/readback, pre-write resolution
  failures and denial, WIA enumerator disposal on success/cancellation/error, and final COM
  object release against an independent Windows COM instance.
- Non-invasive live read-only snapshot recorded earlier on the workstation (not re-run for
  this targeted fix; no live device writes or system changes were performed): 29 audio
  endpoints and 4 active
  sessions (all 4 with instance fingerprints), 1 Bluetooth adapter and 4 devices (paired 4,
  connected 1, BLE 3, battery unavailable), 3 printer queues (spooler running, 0 jobs),
  2 active monitors (HDMI 3840x2160@60, DisplayPort 2560x1440@59.95, Extend), 18
  peripherals (13 present, 5 historical, 6 duplicate groups merged), 0 WIA scanners.

Not physically verified: live radio on/off, pairing/unpairing, Bluetooth connect/disconnect,
default audio/printer changes, print job pause/resume/cancel, monitor switching/projection,
scanner acquisition, real BLE battery reporting, and any device disconnect during a live
write. These require explicitly approved non-production hardware tests; simulated tests do
not claim physical verification.
