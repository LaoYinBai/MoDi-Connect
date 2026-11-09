# Client UI contracts — local candidate

This independent Kotlin/JVM module contains the existing single-active client's display data and
borrowed commands. It depends only on the common plugin SDK; it has no application project,
Android/Compose implementation, concrete transport or protocol dependency. API version follows
the common SDK's `plugin-api.props`, not App Version/Build. It is not a published/stable SDK yet.

## Public entry

`com.modi.connect.ui.contracts.IClientUiBackend` is supplied by host composition. A UI must not create
`MoDiRuntime` or own its startup/shutdown. Read `audioStates: StateFlow<AudioUiState>`; in Compose use
`collectAsState` (or the lifecycle-aware equivalent) and keep navigation/dialog/touch state in the UI.

| Surface | Meaning / authority |
| --- | --- |
| `audioStates` | Read-only client display snapshots; does not authenticate a peer or grant protocol readiness |
| `pluginCatalog.snapshots` | `IPluginCatalogView`, read-only lifecycle/risk/dependency presentation. Default reports external management unavailable; no package execution/installation consent is granted |
| `currentStartRequest`, `selectLink`, `selectLanDevice` | Explicit selection and generation correlation; an observed endpoint is not a trusted peer |
| `requestStart`, `selectPipeline`, `stopStreaming` | Existing selected audio business commands, not a global transport close |
| `prepareStart(request)` | Await the exact authenticated target and business preparation before showing capture consent; false means no capture may start |
| `applyInvitation(presentation)` | Forward opaque scanned text to the approved protocol; do not parse identity or wire fields in UI |
| `applyP2pPair` | Historical DTO entry, rejected by NextCore; Core1.0 QR data is not compatible |
| `pluginImports` / `pluginCommands` | Selected trusted UI receives actual review/confirm/management commands; defaults are absent, not fake success |
| `setPermissionRequesting`, `cancelPermissionRequest`, `reportError` | Report UI permission results/status; does not acquire a native permission or projection |
| `setStreamVolume`, hardware-volume commands | Request audio settings changes through backend policy |
| Pairing/reset/disconnect/diagnostic commands | Existing explicit user operations; handle backend failures and avoid running them as discovery probes |

`LinkStartRequest` correlates this compatibility UI's choice/generation only. `LinkChoice` represents
the current four menu choices; it is not the generic transport catalogue and does not define wire
constants. Future WAN/ZigBee plugins use the generic SDK's transport descriptors. Legacy wire mapping
is kept exclusively in the application's compatibility adapter, outside these contracts.

Display models retain their existing package/type names to avoid changing every valid consumer.
`ConnectionState` is the compatibility client's observed status, not NextCore's authenticated Session
state machine. Do not derive `Ready` or multi-device support from its labels.

## Minimal consumer

```kotlin
// backend is supplied by the host; never construct a backend from an Activity.
val state by backend.audioStates.collectAsState()
Text(state.statusMessage)
// On an explicit user action, correlate the target rather than connecting every discovered endpoint:
val request = backend.currentStartRequest()
backend.requestStart(request)
```

UI disposal ends only UI subscriptions, jobs and resources. Native permission/ActivityResult/FGS
bridges belong to the Android platform integration; no Activity/MediaProjection or backend lifetime
method is exposed here. The platform mounting profile and full resource/component implementation
live in separate modules; this data module alone does not establish their platform acceptance.

`UiSurfaceLifetime` is an optional cooperative helper used by the Android surface profile. It owns
only UI work/cleanup: single attachment, tracked Compose jobs and retained asynchronous stop. It has
no backend-close capability; cancellation does not prove completion and failed cleanup stays failed.

The native consent/foreground bridge is documented in the separate
[Android UI platform profile](../ui-android-contracts/README.md); it does not expose raw projection
objects or backend lifetime methods to a UI implementation.

Build from `android/`: `gradlew.bat --offline :ui-client-contracts:build`.
Current application consumer checks: `:app:testDebugUnitTest --tests '*UiClientContractTest'`.

## Current product takeover (candidate API 0.1.22)

The Android Application now creates the sole NextCore product host. The official sender client and selected UI
are protected product definitions in that host. Activity recreation remounts only the UI surface.
Before native capture: select the desired pipeline, await `prepareStart(currentStartRequest())`, then request
permissions through `IAndroidUiPlatform`. Return the exact `ProjectionUiRequest` object; capture consent is
one-shot and bound to a business ID/generation. The UI does not start a foreground service or acquire a
MediaProjection. Native capture does that after consent. On success call `requestStart(currentStartRequest())`.
Switching a running pipeline uses awaited Stop/Prepare/consent/Start. `stopStreaming` stops only audio;
it does not close another plugin's shared Session/connection.

The approved 0.1.1 protocol deliberately rejects NextCore invitations/authentication/Channels. Local
management can start, but there is no old QR/HELLO fallback and no real cross-device readiness claim.

## Generic business controls (candidate 0.1.23)

`businessInstances` is the selected trusted UI's optional `IBusinessInstanceCommands`, not an ordinary
plugin service. After reviewing/installing/enabling a package, call `prepare(pluginId, null)` for a
local instance, or pass a fully authenticated Session ID for a peer instance. Call `start(request)` and
explicit `stop(request)`; Stop awaits resource release and retires only that generated handle.
Cancelling the caller's wait does not abandon the host's operation. UI unmount does not implicitly
stop business. Query snapshots for actual status; failed cleanup is not success. The native built-in
Audio still uses `prepareStart` and the Android platform permission profile. Generic commands cannot
bypass it. The caller never supplies owner IDs or borrows a shared physical connection's close API.

## Explicit peer controls (candidate 0.1.24)

`connections` grants the selected trusted UI the generic `IPeerConnectionCommands`: query providers/
observations/actual protocol Session state; explicitly connect one observation or one approved parsed
invitation endpoint; issue an owned invitation and explicitly listen on a provider. Close the issued
lease and cancel/join your listener when that intent ends; transferred Sessions remain core-owned.
Provider IDs are extensible and are not restricted to `LinkChoice`. Missing approved capability
rejects before native preparation. No peer is trusted by name/address, and no discovery action
connects. Remembered-peer revocation blocks future reconnect, not another business's live Session.

## Explicit idle Session close (candidate 0.1.26)

The selected UI's `Connections.CloseIdleSessionAsync` / `connections.closeIdleSession` returns true
for closed/already-absent Sessions, false while any prepared/running business binding or Channel is
owned. Stop only your own business first and await cleanup. Busy never means permission to force
close another business. Ordinary Audio Stop keeps its Session; explicit target replacement/clear
releases an idle Session and leaves a busy one core-owned. Session loss retires only associated
peer instances; unrelated local instances survive. Cancellation ends the caller wait, never proves
cleanup complete; the core retains the close operation and exposes failures.
