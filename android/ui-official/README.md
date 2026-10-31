# Official Android UI — local candidate

This Android library owns the existing Compose pages, navigation, theme, typography and scanner UI.
It references `ui-android-contracts` (and its pure client profile), never the application, concrete
transport, protocol binary or private backend implementation. Layout, visible strings, preference
keys and the five locked font files are preserved. Launcher identity stays in the application.

Public backend commands and data are defined in [ui-client-contracts](../ui-client-contracts/README.md).
Native consent uses [ui-android-contracts](../ui-android-contracts/README.md). The application owns
the backend and native projection lifetime; the UI only borrows those interfaces.

`OfficialAndroidUiPlugin : IAndroidUiPlugin` is the bundled root. Generic host initialization needs no
Activity/backend; `mount(backend, platform)` creates a managed `IAndroidUiSurface`. MainActivity renders
`surface.Content()` and does not assemble layouts or themes. A recreated Activity's mount waits for
the previous surface's real cleanup; failure remains failure, without discarding the old owner.

The surface owns subscriptions, Compose scopes, pending consent and scanner resources. Scanner bind
uses only its own Preview/ImageAnalysis; no global `unbindAll`, no blocking future get on disposal.
Late provider/barcode callbacks are ignored, and cleanup awaits analyzer exit and outstanding image
frames before scanner release. Unmount never closes backend/session/shared transports.
See the profile README for method contracts and the independent example for replacement UI consumption.
Downloaded Android UI code loading is not established here.

From `android/`: `gradlew.bat --offline :ui-official:assembleDebug :app:testDebugUnitTest :app:assembleDebug`.
This is not device/visual/rotation/streaming acceptance or proof of new wire capability.
