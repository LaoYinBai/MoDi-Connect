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
Current backend façades still bridge the compatibility backend; this profile grants no new wire,
authentication or multi-channel support. Native UI mount/lifecycle integration is the next P14 slice;
do not invent an unsupported dynamic UI loader or claim its completion from this façade alone.
