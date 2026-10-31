# Minimal replacement UI consumer

Build from the application source root:

```powershell
dotnet build windows/PluginFixtures/AlternateUi/AlternateUi.csproj -c Release
dotnet test windows/MoDi.Presentation.Tests -c Release --filter FullyQualifiedName~AlternateUiConsumerTests
```

This independent project references only the [public Avalonia profile](../../MoDi.Ui.Avalonia.Contracts/README.md).
It does not reference Desktop, official Presentation, Runtime implementations or transports.
It receives backend services from the host, reads/subscribes to receiver state, and changes volume
through a public command. Its window, event handlers, response task and cancellation belong to its
attachment; unmount never disposes a backend. The test supplies controlled services, never a real
device/audio output, and does not show a window.

`AlternateUiPlugin.Declaration` is its single-end UI manifest. Generic plugin initialization registers
cleanup; UI mounting occurs separately on the dispatcher. Track command tasks and wait for them when
unmounting; a late posted UI update must check the closed generation. A failed cleanup cannot authorize
replacement. Host shutdown is requested through ExitRequested, never by obtaining Runtime internals.

This is a bundled/static integration example, not a downloadable native UI package or production UI.
The SDK/profile have not been publicly published. When publication is approved, replace repository
ProjectReference with matching PackageReference; do not package host SDK or Avalonia framework DLLs
inside a plugin payload. Package admission, framework/resource sharing and compatible type identity
must be supported by the platform before dynamic loading is claimed.
