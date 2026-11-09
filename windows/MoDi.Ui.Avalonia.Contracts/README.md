# Avalonia UI integration profile — candidate

This is the Windows/Avalonia-specific extension surface. It is independent of the official
`MoDi.Presentation` implementation. Reference `MoDi.Ui.Avalonia.Contracts` and the common plugin SDK;
do not reference `MoDi.Desktop`, `MoDi.Runtime` implementation classes or concrete transports.
Version/ABI come from `plugin-api.props`, independently of App Version/Build. Avalonia is pinned
to the host's existing 12.1.0. This profile is a local candidate, not a published/stable SDK claim.

## Backend access

`IAvaloniaUiBackend` exposes borrowed current-client façades:

| Property | Public port | Purpose |
| --- | --- | --- |
| Receiver | `IStateSource<ReceiverSnapshot>` | Read status and subscribe; no initialize/dispose authority |
| Pairing | `IPairingCommands` | QR refresh and explicit target connection |
| Audio | `IAudioSettingsCommands` | Read audio settings and request volume changes |
| Network | `IStateSource<NetworkStatusSnapshot>` | Read existing link presentation |
| Appearance / Images | `IAppearanceService` / `IImageSelectionService` | Existing theme and user-selected image operations |
| Startup / Personalization | `IStartupService` / `IPersonalizationResetService` | Explicit user settings operations |
| Logs / Content | `ILogExportService` / `IMarkdownContentProvider` | Export and read content through platform services |
| Navigation / Clipboard | `IExternalNavigationService` / `IClipboardService` | Approved external destinations and clipboard operations |
| Plugins | `IPluginCatalogService` | Host-enforced plugin commands and snapshots |
| Features | `IReadOnlyList<IBuiltInFeature>` | Descriptors and activation; page navigation belongs to UI |
| ProductVersion / Clock / Onboarding | Display version, `TimeProvider`, optional `IOnboardingService` | No Build/Commit display; UI timers; optional onboarding |

The exact signatures and state/result types live in source. This is the existing single-active
client presentation profile, **not** the generic multi-peer/session API or a fixed catalogue of all
future capabilities. New functionality uses declared capabilities and `IPluginContext.Services`;
do not add feature-specific branches to Runtime or assume every transport fits the old `LinkKind` enum.

`AvaloniaUiBackend` constructs the borrowed façade and wraps receiver/network/audio/pairing so
ordinary casts cannot obtain their legacy lifetime interfaces. This prevents accidental ownership
misuse; same-process native code is not a security sandbox. The host remains responsible for permissions,
target confirmation, service admission and application shutdown.

## Consumer example

```csharp
// `backend` is supplied by trusted host composition; do not construct a Runtime to get it.
void Update(ReceiverSnapshot snapshot) { /* update your own immutable UI state */ }
backend.Receiver.SnapshotChanged += Update;
Update(backend.Receiver.Snapshot);
// On UI unmount, unsubscribe your handler. Never close the receiver or shared connection.
backend.Receiver.SnapshotChanged -= Update;
```

Use cancellation tokens for user commands, surface `OperationResult` failures, and keep window/page
state separate from backend state. Unmount/rebuild must dispose only UI subscriptions/tasks/resources.
The production façade is now backed by the sole NextCore product host. Missing approved protocol
capabilities are shown explicitly; the UI profile itself does not supply wire/authentication support.

## UI plugin and mount lifetime

Implement `IAvaloniaUiPlugin : IPlugin`. Its `InitializeAsync` registers owned cleanup with
`IPluginContext.Resources` and must not start a backend or open a window. The trusted platform host
calls `Mount(Application, IAvaloniaUiBackend)` on the UI dispatcher after generic plugin activation.
Return your own `IAvaloniaUiAttachment`; no official ViewModel or `MoDi.Presentation` type is required.

| Attachment member | Contract |
| --- | --- |
| `Window` | Your platform window; mount owns its controls/resources |
| `ExitRequested` | Explicit user intent to exit the application; the host decides shutdown |
| `OnBackendInitializedAsync(token)` | Initialize your own UI content; never initialize the backend again |
| `ShowFailure(code, userMessage)` | Present the supplied safe failure without reaching private diagnostics |
| `UnmountAsync(token)` / `DisposeAsync()` | Stop UI work, unsubscribe, remove owned resources, await real cleanup; never close backend services |

Mount/unmount UI actions run on the dispatcher. A cancelled unmount waiter does not cancel retained
cleanup. Stop must finish before replacement mount; failure does not authorize a replacement. Do not
emit `ExitRequested` while the host unmounts your UI. Dispose only resource dictionaries/styles you
installed, restore your temporary overrides, and leave borrowed host resources intact.

The official implementation is `MoDi.Presentation.Hosting.OfficialUiPlugin`; it owns the original
window, pages, fonts/themes and failure overlay. The application invokes the UI through these public
contracts and activates/releases its IPlugin root through the generic host. UI unmount and application
shutdown are separate operations; the native host awaits shutdown while its dispatcher is still alive.
This is a bundled/static UI integration. Arbitrary downloaded native UI code/resource loading is not
implemented or claimed by this profile.

See the complete [independent replacement UI example](../PluginFixtures/AlternateUi/README.md):
it builds without the official presentation implementation, reads status and invokes an audio setting
through the same public backend, then unmounts without disposing that backend. This is a tested static
consumer, not evidence of a production dynamic UI loader.

## Selecting a replacement frontend (trusted host composition)

Supply `new AvaloniaUiPluginRegistration(MyUi.Declaration, () => new MyUi())` as
`ProductionHostContext.UiPlugin` in the native application composition. The default remains the
official bundled UI. Only this composition choice changes; Kernel and backend services do not.
The registration pairs an immutable declaration with a fresh root factory, requires the UI role,
and does not instantiate code while the backend bootstraps without a window. Generic host admission
still validates declaration/compatibility; registration does not bypass package review or consent.

Frontend code references this public profile only; it must not reference `ProductionHostContext`
or the native application to access backend services. Host integration selects it, activates its
`IPlugin` root and supplies the borrowed backend to `Mount`. No runtime UI replacement or downloaded
native UI loader is introduced. The independent `AlternateUi` fixture is the minimal consumer example.

## Optional edition extension

Controlled edition compositions may provide `IOfficialAvaloniaUiBackend : IAvaloniaUiBackend` with
borrowed `IUpdateService Updates`, and `IOfficialAvaloniaUiAttachment : IAvaloniaUiAttachment` with
`Task CheckForStartupUpdateAsync(CancellationToken)`. These optional interface declarations ship with the shared candidate SDK;
a community backend need not implement them. A replacement UI must
handle their absence without creating private updater implementations or inferring capabilities
from a version string.

Update popup/card/view-model lifecycle belongs to the UI attachment. Explicit installer restart and
rollback retain existing host-side update policy; the extension is not direct Runtime disposal or
credential/loader access. Native host acknowledges the existing update health pipe before invoking
the startup-check hook, so network checks cannot delay health acknowledgement. This optional profile
does not imply a stable public package, arbitrary dynamic UI loading or protocol readiness.

## Candidate 0.1.22 management ports

`PluginImports` and `PluginCompanions` are optional controls granted only to the selected trusted UI.
Review a local package or GitHub/npm source, show the actual review and obtain user confirmation bound
to its request/hash, then call confirm. No npm scripts run and review never proves a security sandbox.
`Plugins` provides the actual host-enforced enable/uninstall/lifecycle/risk catalog. An ordinary plugin
does not acquire these controls by claiming a UI role. No control grants application shutdown ownership.

## Optional edition types are shared metadata (candidate 0.1.25)

`IOfficialAvaloniaUiBackend` and `IOfficialAvaloniaUiAttachment`, and their update DTO/interface,
are declared in the common SDK in both editions. A replacement UI can safely check the optional
interface at runtime without TypeLoadException. Community does not implement the update backend;
handle absence and do not infer it from version or brand. Public declarations grant no updater,
credential, executable download or shutdown authority to ordinary plugins. IUpdateService is a
native IHostControl, not an ordinary published service. Only official native composition supplies it.
Display ProductVersion only; internal Build fields are for updater/developer diagnostics.
