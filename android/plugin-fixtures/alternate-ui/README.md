# Independent Android UI consumer

This static example references only `ui-android-contracts`, ordinary Compose Material and the same
Lifecycle version used by the application. It does not reference the official UI, app implementation,
Runtime implementation, audio pipeline, concrete transport or protocol library.

`AlternateAndroidUiPlugin : IAndroidUiPlugin` declares a single-end UI role. The generic host supplies
`IPluginContext` and owns its lifecycle; `mount` borrows `IClientUiBackend`/`IAndroidUiPlatform` and returns
`ComposeUiSurface`. It reads `audioStates` and, only on an explicit button click, calls
`setStreamVolume(0.5f)`. It never creates/disposes a backend. Release waits for its UI surface only.

Start with this source when writing a replacement UI; add your own layouts inside `ComposeUiSurface`.
Use `rememberUiCoroutineScope` for asynchronous UI work and the documented UI-owned cleanup helper
for native resources. Wait for `unmount` before replacement. Do not embed a second backend, ship host
SDK/framework copies or treat discovered device data as authorization to connect.

From `android/`: `gradlew.bat --offline :plugin-fixtures:alternate-ui:assembleDebug`.
`UiPluginRootTest` initializes/releases both roots via the real generic host without native resources.
Pure lifetime tests exercise disposal/worker barriers/failure/cancelled wait. These are not actual
rendered/device interactions, native code isolation or proof of a downloaded UI loader. No extra APK
is installed by this example and production still selects the official UI.
