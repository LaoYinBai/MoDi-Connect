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

The current compatibility host implements this bridge in `platform/ui/AndroidUiPlatform`. A process
owner supplies `IClientUiBackend`; Activity/Compose borrows it, so UI rebuild does not recreate or close
connections. Android process termination is not a clean shutdown callback guarantee. Existing foreground
services, permission rules and cold-start recovery remain necessary.

This slice does not yet provide the complete Compose UI plugin/resources module or dynamic native UI
loading. It does not prove real system consent/FGS/rotation/streaming acceptance, or new protocol readiness.
Controlled correlation/owner tests and app compilation are recorded separately from device verification.
