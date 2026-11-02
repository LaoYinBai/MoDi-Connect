using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Protocols;

public abstract record ProtocolCompanionEvent(ProtocolSessionBinding Binding);
/// <summary>Authenticated-session proposal only, never local consent to download/execute.</summary>
public sealed record ProtocolCompanionRequest(ProtocolSessionBinding Binding, Guid RequestId, PluginId PluginId,
    string Source, IReadOnlyList<RemoteCapabilityRequirement> Requirements) : ProtocolCompanionEvent(Binding);
/// <summary>Remote half's reported state, never a Channel/Ready grant for the local business.</summary>
public sealed record ProtocolCompanionDecision(ProtocolSessionBinding Binding, Guid RequestId,
    PluginCompanionPhase Phase) : ProtocolCompanionEvent(Binding);
/// <summary>Optional approved Session facet. Events are already decoded/validated by the binary for this exact
/// binding. Adapter owns wire framing, ordering and replay policy; the application does not invent an envelope.</summary>
public interface IProtocolCompanionSession : IHostControl
{
    ProtocolSessionBinding Binding { get; }
    IAsyncEnumerable<ProtocolCompanionEvent> ReceiveEventsAsync(CancellationToken cancellationToken);
    Task SendRequestAsync(ProtocolCompanionRequest request, CancellationToken cancellationToken);
    Task SendDecisionAsync(ProtocolCompanionDecision decision, CancellationToken cancellationToken);
}
