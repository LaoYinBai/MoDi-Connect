# Historical Core 1.0 regression fixtures

These sources compile only into MoDi.Desktop.Tests. They preserve existing algorithm,
permission, teardown and compatibility regression assertions during C08 retirement.
They are not an application fallback, SDK dependency, product plugin or shipped asset.
The real desktop assembly has a reflection assertion rejecting these orchestrators and
a direct protocol codec reference. Current replacements live in NextCore product,
Audio and independent transport modules. Historical source remains recoverable at
parent commit 7b5ce60; no owner draft or historical tag was changed.

## Protected Architecture Evolution Seams vs. Retired Fixtures

- **Protected Evolution Seams (DO NOT DELETE)**: Cross-module contracts and registries under `MoDi.App.Contracts`, `MoDi.Runtime`, `MoDi.Peers`, `MoDi.Sessions`, and transport packages — including `TransportRegistry`, `SessionRegistry`, `ChannelRouter`, `LegacyTransportSessionAdapter`, `LegacySessionObserver`, `LegacyAudioChannelAdapter`, `DevMultiSessionCoordinator` (default disabled), and `scripts/architecture/connectivity-model-vectors.json` — are preserved architectural evolution seams enforced by `MoDi.Architecture.Tests`.
- **Retired Regression Fixtures (Test-Only)**: Source files inside `LegacyCore1Fixtures/` (`AudioEngine`, legacy `ReceiverController`, legacy codec/frame helpers) exist strictly to anchor legacy behavior assertions during test runs and must never be treated as active production fallbacks.
