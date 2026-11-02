using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Protocols;

/// <summary>Native approved Session facet. Host pushes actual versioned local publications; the protocol
/// owns negotiation/encoding/withdrawals. No registry or plugin implementation is exposed to it.</summary>
public interface IProtocolLocalCapabilities : IHostControl
{
    ProtocolSessionBinding Binding { get; }
    /// <summary>Replaces the complete snapshot, including an empty list for withdrawal. Completion is local
    /// processing only, never proof that the peer has granted a Channel or started business work.</summary>
    Task UpdateLocalCapabilitiesAsync(IReadOnlyList<ProvidedService> capabilities, CancellationToken cancellationToken);
}
