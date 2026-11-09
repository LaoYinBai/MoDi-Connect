# Historical Core 1.0 regression fixtures

Only the unit-test source set compiles these retired orchestrators, links and wrappers.
They preserve algorithm and shutdown regression assertions, not a production fallback.
The application manifest exposes only NextCoreCaptureService. Production app code has
no direct protocol JVM dependency; only protocol-adapter consumes the approved binary.
Current UI selection is owned by AndroidApplicationComposition and the sole product Host.
The historical UiHostComposition fixture does not verify the real production UI takeover.
Parent baseline bd1edaa and previous tags retain the old sources for archival recovery.
