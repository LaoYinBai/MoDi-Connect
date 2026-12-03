using System;
using System.Collections.Generic;
using System.Net;
using System.Net.NetworkInformation;
using System.Linq;
using MoDi.Runtime;
using MoDi.Transports.Lan;
using MoDi.Transports.Lan.Windows;

namespace MoDi.Desktop.Composition;
internal sealed partial class NextCoreProductComposition
{
    internal WindowsLanTransportPlugin? NativeLan { get; private set; }
    internal MoDi.Transports.Usb.Windows.WindowsUsbTransportPlugin? NativeUsb { get; private set; }
    internal MoDi.Transports.Bluetooth.BluetoothTransportPlugin? NativeBluetooth { get; private set; }
    internal MoDi.Transports.P2p.Windows.WindowsP2pTransportPlugin? NativeP2p { get; private set; }
    // Explicit native composition; Open(profile) remains a platform-free SDK/test composition, not a fallback.
    internal static NextCoreProductComposition OpenNative(string ownedProfileRoot, IEnumerable<HostPluginDefinition>? productDefinitions = null)
    {
        var state = OpenNativeState(ownedProfileRoot, out var identity);
        try { return new(state, ownedProfileRoot, nativePlatform: true, productDefinitions: productDefinitions, identity: identity); }
        catch { state.Dispose(); throw; }
    }

    private static MoDi.State.NextCoreStateStore OpenNativeState(string profile, out MoDi.State.ProtectedLocalIdentity? identity)
    {
        identity = null;
        if (!MoDi.Protocol.Adapter.ApprovedProtocolPlugin.IsIntegrationBuild) return MoDi.State.NextCoreStateStore.Open(profile);

        var crypto = MoDi.Protocol.Adapter.ApprovedProtocolPlugin.GetIntegrationIdentityCrypto();
        identity = new MoDi.State.ProtectedLocalIdentity(profile,
            Platform.Storage.WindowsIdentityProtection.Protect, Platform.Storage.WindowsIdentityProtection.Unprotect,
            crypto.PublicKey, crypto.Sign);
        return MoDi.State.NextCoreStateStore.OpenBound(profile, identity, crypto.InitialPeerId);
    }
    private IEnumerable<HostPluginDefinition> CreatePlatformTransportDefinitions(string profile)
    {
        var address = Network.LanAddressSelector.GetAdvertisedAddresses().FirstOrDefault();
        var nic = address == null ? null : NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => item.GetIPProperties().UnicastAddresses.Any(value => value.Address.Equals(address)));
        var index = nic?.GetIPProperties().GetIPv4Properties()?.Index ?? 0;
        var plugin = NativeLan = address != null && index > 0
            ? new WindowsLanTransportPlugin("0.0.0.0", 0, "MoDi-" + LocalPeer.Value[..Math.Min(8, LocalPeer.Value.Length)], address, (uint)index)
            : new WindowsLanTransportPlugin("0.0.0.0", 0);
        yield return new(LanTransportPlugin.Declaration, () => plugin,
            AttachNative: (value, context, token) => Transports.AttachAsync(LanTransportPlugin.Declaration, value, context, token));
        var usb = NativeUsb = new MoDi.Transports.Usb.Windows.WindowsUsbTransportPlugin(AppContext.BaseDirectory, System.IO.Path.Combine(profile, "nextcore2", "runtime", "usb"));
        yield return new(MoDi.Transports.Usb.UsbTransportPlugin.Declaration, () => usb,
            AttachNative: (value, context, token) => Transports.AttachAsync(MoDi.Transports.Usb.UsbTransportPlugin.Declaration, value, context, token));

        var bluetooth = NativeBluetooth = new MoDi.Transports.Bluetooth.BluetoothTransportPlugin(
            () => new MoDi.Transports.Bluetooth.Windows.WindowsBluetoothAcceptServer(TransportIdentity.BluetoothServiceUuid));
        yield return new(MoDi.Transports.Bluetooth.BluetoothTransportPlugin.Declaration, () => bluetooth,
            AttachNative: (value, context, token) => Transports.AttachAsync(MoDi.Transports.Bluetooth.BluetoothTransportPlugin.Declaration, value, context, token));

        var p2p = NativeP2p = new MoDi.Transports.P2p.Windows.WindowsP2pTransportPlugin();
        yield return new(MoDi.Transports.P2p.P2pTransportPlugin.Declaration, () => p2p,
            AttachNative: (value, context, token) => Transports.AttachAsync(MoDi.Transports.P2p.P2pTransportPlugin.Declaration, value, context, token));

    }
}

