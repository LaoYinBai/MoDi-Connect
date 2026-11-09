# Android native UI integration — candidate

This Android library is separate from the pure client UI contract module and from the official UI
implementation. It exposes Android `Intent` only as an explicitly platform-scoped interface; common
plugin SDK/backend contracts remain free of Activity/MediaProjection/Compose types. Version follows
`ui-client-contracts` and ultimately `plugin-api.props`; it is not a published stable package.

## IAndroidUiPlatform

| Member | Host/UI responsibility |
| --- | --- |
| `productVersion` | Host reads the actual installed display version; do not display internal Build/Commit |
| `createProjectionRequest(target)` | Explicit user action; host validates current request, prepares its foreground service, returns a correlated request object |
| `completeProjectionRequest(request, resultCode, data)` | Pass the exact issued object; host consumes once and rechecks target generation before acquiring native projection |
| `cancelProjectionRequest(request)` | Release only that pending preparation; stale objects cannot cancel another request or a live projection |
| `openKeepAliveSettings`, `shareDiagnostics` | Platform-owned settings/share UI, not backend lifecycle authority |

Use `rememberLauncherForActivityResult` with `ProjectionUiRequest.intent`. Return the same request
object with the result. On UI disposal cancel only your still-pending request; never close a backend
or stop a global service yourself. Lost/stale/replayed results must be rejected rather than applied
to a new generation. This correlation prevents accidental ownership errors, not malicious-code attacks.

The native NextCore host implements this bridge in `platform/ui/AndroidUiPlatform`. A process
owner supplies `IClientUiBackend`; Activity/Compose borrows it, so UI rebuild does not recreate or close
connections. Android process termination is not a clean shutdown callback guarantee. Existing foreground
services, permission rules and cold-start recovery remain necessary.

## Managed UI plugin and surface

`IAndroidUiPlugin : IPlugin` is the Android-only mounting contract. Initialize with the generic host;
initialization must not require an Activity, create a backend or acquire native capture/camera resources.
Declare `PluginRole.Ui` and `PluginDeployment.SingleEnd` in `PluginManifest`; UI API compatibility uses
the SDK version, independently of the displayed app version. Use a fresh root for a new plugin load.

| Member / helper | Contract |
| --- | --- |
| `mount(backend, platform): IAndroidUiSurface` | Main-dispatcher mount, borrowed command/native profiles only. Wait for previous surface cleanup before replacement; propagate failure |
| `IAndroidUiSurface.Content()` | Render once in the Activity's composition; host must not mount the same surface in two trees |
| `unmount()` | Hide/remove this UI, await actual composition disposal, UI work and owned cleanup. Never close backend/session/shared transport |
| `ComposeUiSurface { ... }` | Optional shared implementation of the surface lifecycle, used by both bundled examples |
| `rememberUiCoroutineScope()` | Compose scope tracked until actual job completion, including cancellation cleanup; use for UI commands/scroll work |
| `LocalUiSurfaceLifetime.current.defer { ... }` | Register only this surface's retained native cleanup. Register while active; release promptly on removal and let this callback await its retained cleanup |

The helper uses `UiSurfaceLifetime` from the pure UI profile: visibility/single attachment, UI-owned
work, deferred cleanup and retained stop. Caller cancellation ends only that wait. Failed cleanup
never reports `isStopped`; do not construct a replacement to conceal a failed stop. Compose-owned
animations/effects retain their framework lifetimes; any extra asynchronous native resource or job
must be registered explicitly. This is cooperative ownership, not a malicious-code sandbox.

Native host example (backend owned by process, outside Activity):

```kotlin
lifecycleScope.launch {
    val surface = initializedUiPlugin.mount(processBackend, processPlatform)
    setContent { surface.Content() }
}
// Removing/recreating Activity disposes only its surface. Before explicit replacement:
surface.unmount() // wait; do not dispose processBackend
```

Actual roots: [official UI](../ui-official/README.md) and the independent
[alternate UI example](../plugin-fixtures/alternate-ui/README.md). The latter only references this
public profile. The application's `AndroidApplicationComposition` registers the root in its sole product `PluginRuntimeHost`;
the kernel itself has no Compose/official-UI import or UI-specific branch.

Supported here: bundled/static Android UI implementations and source-level profile consumption.
Downloaded native UI loading, published SDK packaging and malicious-code isolation are not established.
Controlled tests/builds do not prove real consent/FGS/rotation/streaming/device acceptance or new
protocol readiness; those evidence levels remain separate.

## Selecting a replacement frontend (trusted host composition)

The native application chooses `AndroidUiPluginRegistration(MyUi.declaration) { MyUi() }` when
constructing its `UiHostComposition`; the default remains the official bundled UI. The same
registration can be used by another native host with generic `PluginRuntimeHost`: register its
manifest/factory, activate that ID, then call `mount` with the borrowed backend and platform ports.
No Kernel edit, official UI dependency or private backend cast is needed by the frontend module.
The factory must create a fresh root for each activation. Registration requires the UI role but
does not grant package admission, permissions or proof of safety. Static frontend selection is
not a downloaded-code loader or a runtime hot-switch operation.

## Optional edition extension

Controlled edition SDK compositions may add `IEditionAndroidUiPlatform : IAndroidUiPlatform` with
`updates: com.modi.connect.update.IEditionUpdateCapability`. It supplies read-only update/channel
flows and existing check/download/install/skip/recovery commands; UI never constructs an updater or
receives credentials. It is optional, not a requirement of `IAndroidUiPlugin` and not part of the bare
community profile. Missing extension remains unavailable rather than crashing a replacement host or
claiming the application is already latest.

The edition profile's `editionUpdatesOrUnavailable()` helper handles absence without native calls.
Rendering lives in the UI plugin, not the capability interface. Downloaded native UI loading and
direct backend shutdown are not granted. The declarations and absence fallback are part of this shared profile;
do not infer availability from App Version. This is still a local SDK candidate, not a published API.

The native application selects `AndroidUiPluginRegistration` in `AndroidApplicationComposition`.
Its UI definition joins the same protected product Host as the backend, not a parallel UI-only Host.
A replacement implements this profile and is selected by native product composition; unmounting it
does not stop the product or another business. Current appearance is not part of the backend SDK.

## Optional edition metadata (candidate 0.1.25)

Both editions ship the declaration of `IEditionAndroidUiPlatform` and the data-only update contract.
Use `platform as? IEditionAndroidUiPlatform` and handle null. Only official composition supplies the
service. `IEditionUpdateCapability` is IHostControl and cannot be published/acquired as an ordinary
plugin service. No updater, credential, executable delivery or installation algorithm is included
in this shared SDK. Internal versionCode/Build fields are never a user-facing version label.
