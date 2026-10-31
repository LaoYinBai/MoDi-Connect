# Official Android UI — local candidate

This Android library owns the existing Compose pages, navigation, theme, typography and scanner UI.
It references `ui-android-contracts` (and its pure client profile), never the application, concrete
transport, protocol binary or private backend implementation. Layout, visible strings, preference
keys and the five locked font files are preserved. Launcher identity stays in the application.

Public backend commands and data are defined in [ui-client-contracts](../ui-client-contracts/README.md).
Native consent uses [ui-android-contracts](../ui-android-contracts/README.md). The application owns
the backend and native projection lifetime; the UI only borrows those interfaces.

`MoDiApp(backend, platform)` currently renders the complete existing UI. Managed `IPlugin` mounting
is the next P14 slice; a library split alone is not a completed plugin lifecycle. UI teardown must
only release its own subscriptions, jobs, pending consent and camera use cases, never shared backend
services or global camera bindings. Downloaded Android UI code loading is not established here.

From `android/`: `gradlew.bat --offline :ui-official:assembleDebug :app:testDebugUnitTest :app:assembleDebug`.
This is not device/visual/rotation/streaming acceptance or proof of new wire capability.
