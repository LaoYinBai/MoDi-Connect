using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Transports;

namespace MoDi.App.Contracts.Protocols;

/// <summary>One authorized physical attempt, before there is an authenticated remote Peer or Session.
/// ExpectedPeer is an optional constraint, never identity evidence. Incoming requires a user-authorized listener.</summary>
public sealed record ProtocolAdmissionBinding(PeerId LocalPeer, PeerId? ExpectedPeer, ConnectionId ConnectionId,
    ExecutionGeneration AttemptGeneration, bool Incoming);

/// <summary>Exclusive provisional I/O. No Session, socket access or physical-close authority. All I/O must
/// quiesce before BindSession; the approved implementation preserves its buffered/cryptographic state internally.</summary>
public interface IProtocolAdmissionUsage : IHostControl
{
    ProtocolAdmissionBinding Binding { get; }
    TransportProviderDescriptor Descriptor { get; }
    bool IsActive { get; }
    Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken);
    IAsyncEnumerable<ReadOnlyMemory<byte>> ReceiveAsync(CancellationToken cancellationToken);
}

/// <summary>The confirmed invitation is available only during its provisional admission.</summary>
public interface IProtocolInvitationAdmissionUsage : IProtocolAdmissionUsage
{
    string? GetInvitationPresentation();
}

/// <summary>Explicit SAS pairing mode selected by the local owner for this provisional attempt only.</summary>
public interface IProtocolSasAdmissionUsage : IProtocolAdmissionUsage
{
    ProtocolAuthorizationMode? GetSasAuthorizationMode();
}

/// <summary>Explicit PAKE prover parameters and borrowed secret for this provisional attempt only.</summary>
public interface IProtocolPakeAdmissionUsage : IProtocolAdmissionUsage
{
    ProtocolAuthorizationMode? GetPakeAuthorizationMode();
    ReadOnlyMemory<byte> GetPakeParameters();
    bool UsePakeSecret(Func<ReadOnlySpan<byte>, bool> operation);
}

/// <summary>Optional approved-binary native profile, not exposed through plugin service resolution.
/// Admit returns only authenticated identity evidence for this exact attempt, not a peer claim or discovery result.</summary>
public interface IProtocolAdmissionControl : IHostControl
{
    Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken cancellationToken);
}
public interface IProtocolAdmissionLease : IHostControl
{
    ProtocolAdmissionBinding Binding { get; }
    PeerId VerifiedPeer { get; }
    bool IsCurrent { get; }
    /// <summary>Called once, after provisional I/O drains. Success transfers approved internal state to the
    /// returned Session; failure retains it here. The existing exact-binding/live-auth checks still apply.</summary>
    Task<IProtocolSessionLease> BindSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken cancellationToken);
    /// <summary>Drains only provisional work. After successful BindSession, must not close that Session or its I/O.</summary>
    Task CloseAsync(CancellationToken cancellationToken);
}
