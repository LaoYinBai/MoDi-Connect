# Historical Core 1.0 regression fixtures

Only the unit-test source set compiles these retired orchestrators, links and wrappers.
They preserve algorithm and shutdown regression assertions, not a production fallback.
The application manifest exposes only NextCoreCaptureService. Production app code has
no direct protocol JVM dependency; only protocol-adapter consumes the approved binary.
Current UI selection is owned by AndroidApplicationComposition and the sole product Host.
The historical UiHostComposition fixture does not verify the real production UI takeover.
Parent baseline bd1edaa and previous tags retain the old sources for archival recovery.

## Protected Architecture Evolution Seams vs. Retired Fixtures

- **Protected Evolution Seams (DO NOT DELETE)**: Cross-module registries and adapters across `:core-contracts`, `:core-runtime`, `:core-peers`, `:core-sessions`, and transport modules — including `TransportRegistry`, `SessionRegistry`, `ChannelRouter`, `LegacyTransportSessionAdapter`, `LegacySessionObserver`, `LegacyAudioChannelAdapter`, `DevMultiSessionCoordinator` (default disabled), and `scripts/architecture/connectivity-model-vectors.json` — are preserved architectural seams enforced by `MoDi.Architecture.Tests` and vector tests.
- **Retired Regression Fixtures (Test-Only)**: Source files inside `legacyfixtures/` are compiled only into unit tests to preserve historical behavior assertions and must never be re-introduced as runtime fallbacks.
