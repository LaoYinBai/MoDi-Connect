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
    // Explicit native composition; Open(profile) remains a platform-free SDK/test composition, not a fallback.
    internal static NextCoreProductComposition OpenNative(string ownedProfileRoot)
    {
        var state = MoDi.State.NextCoreStateStore.Open(ownedProfileRoot);
        try { return new(state, ownedProfileRoot, nativePlatform: true); } catch { state.Dispose(); throw; }
    }
    private IEnumerable<HostPluginDefinition> CreatePlatformTransportDefinitions()
    {
        var address = Network.LanAddressSelector.GetAdvertisedAddresses().FirstOrDefault();
        var nic = address == null ? null : NetworkInterface.GetAllNetworkInterfaces().FirstOrDefault(item => item.GetIPProperties().UnicastAddresses.Any(value => value.Address.Equals(address)));
        var index = nic?.GetIPProperties().GetIPv4Properties()?.Index ?? 0;
        var plugin = NativeLan = address != null && index > 0
            ? new WindowsLanTransportPlugin("0.0.0.0", 0, "MoDi-" + LocalPeer.Value[..Math.Min(8, LocalPeer.Value.Length)], address, (uint)index)
            : new WindowsLanTransportPlugin("0.0.0.0", 0);
        yield return new(LanTransportPlugin.Declaration, () => plugin,
            AttachNative: (value, context, token) => Transports.AttachAsync(LanTransportPlugin.Declaration, value, context, token));
    }
}

