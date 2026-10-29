# Raw LAN integration fixture

This is a controlled test host, not the product, a new MoDi protocol, or an authenticated session.
It advertises the actual bound port on an explicitly selected IPv4 interface, receives the raw
vector `01 02 03 04 05 06`, replies `06 05 04 03 02 01`, closes its resources and rebinds its port.

Build with the configured .NET SDK:

```powershell
& 'C:/Program Files/dotnet/dotnet.exe' build windows/PluginFixtures/LanPeerProbe/LanPeerProbe.csproj -c Release
```

Run from the application repository using the actual LAN address/interface, a unique service label
and a new evidence directory (never reuse a stale `ready.json`):

```text
dotnet windows/PluginFixtures/LanPeerProbe/bin/Release/net10.0/LanPeerProbe.dll <pc-ip> <interface-index> <unique-service-name> <evidence-directory>
```

After `ready.json` exists, invoke the already-built standalone Android plugin-hosting test APK with
the task-owned ADB server and **only the explicitly authorized device**:

```text
adb -P <task-server-port> -s <authorized-serial> shell am instrument -w -r -e class com.modi.connect.pluginhosting.LanNsdRuntimeTest#actualAndroidRegistrationResolvesMetadataAndExplicitPeerFixtureCanExchangeRawBytes -e lanFixtureName <ready.name> -e lanFixtureEndpoint <ready.endpoint> com.modi.connect.pluginhosting.test/androidx.test.runner.AndroidJUnitRunner
```

Without these two optional arguments the Android test verifies its own DNS-SD lifecycle only.
Both arguments are required for physical-PC integration. Discovery of an arbitrary service does
not authorize a connection. Only exact known fixture metadata is selected; no pairing/identity
or application `Ready` is inferred from the raw exchange.

Evidence is successful only when Android reports the matching raw reply **and** the PC exits 0
with `result.json` and successful `cleanup.json`. The 60-second host deadline is a test guard,
not a product timeout or retry policy. A failed run records `failure.json` and must remain failed.

The process is the configured `dotnet.exe`. Existing firewall rules for the installed product
do not necessarily apply to it. If host/network policy blocks the fixture, keep that evidence and
obtain the operator's explicit approval for an appropriate controlled test policy. Do not disable
security controls, silently rewrite rules, or claim physical integration passed from loopback tests.
