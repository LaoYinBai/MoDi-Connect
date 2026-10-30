# MoDi experimental plugin SDK

This is a local NextCore candidate, not a stable public SDK or a production plugin loader announcement.
Package/API identity comes from `plugin-api.props`, independently of the application version.
Assembly name and ABI epoch are retained for compatible binary consumption.

Supported candidate contracts are the reviewed Plugins, Channels and Transports API baseline.
Candidate 0.1.6 adds optional `IChannelMessageLease` (same usage, one receive consumer) for normalized
payload and explicitly sized channel sequence metadata. It does not change the raw `IChannelLease` API,
define a wire envelope, authenticate a peer, or grant an unsupported protocol capability. Providers must
never invent sequence metadata from arrival order; consumers must reject unsupported sequence spaces.
Other types in the assembly are not automatically a supported extension surface.
Reference the SDK; do not ship its DLL in a plugin payload. Private libraries belong to each plugin inventory.
Same-process loading is not a malicious-code sandbox. Risk review does not prove code safe.

The repository's existing LICENSE is included without changing its terms.
Public documentation and package publication require separate approval.
