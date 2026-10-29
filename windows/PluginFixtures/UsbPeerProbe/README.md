# Explicit USB byte-stream fixture

This is a test program, not an application wire protocol or authenticated session.
Start only after the physical Android serial and task-owned ADB server have been confirmed.
No daemon startup, kill, device fallback, shell or persistent forward is performed by this program.

1. Build `dotnet build windows/PluginFixtures/UsbPeerProbe -c Release`.
2. Build and install the standalone `android/plugin-hosting` debug test APK without overwriting the product.
3. On the selected device run the instrumentation class `com.modi.connect.pluginhosting.UsbRawRuntimeTest`,
   passing `-e usbPeerProbe true`. Read `INSTRUMENTATION_STATUS: usbPort=<port>` from its output.
4. Within its 60-second fixture deadline run:

   `dotnet windows/PluginFixtures/UsbPeerProbe/bin/Release/net10.0/UsbPeerProbe.dll <task-adb-port> <confirmed-serial> <usbPort> <evidence-directory>`

The fixture checks a deterministic 524288-byte echo across the real ADB device service, joins owned socket
shutdown, and checks Android listener-port rebinding. Windows `result.json` and instrumentation `OK (1 test)`
are both required; one side alone does not prove the exchange. Compare ADB forward maps before/after separately.
Neither fixture loads a MoDi Protocol artifact or certifies identity, audio, production integration, or OS shutdown.
