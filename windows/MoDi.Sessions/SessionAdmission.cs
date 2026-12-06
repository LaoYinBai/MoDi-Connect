using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;

namespace MoDi.Sessions;

public sealed partial class SessionDirectoryPlugin
{
    public PeerId LocalPeer => sessions.LocalPeer;

    /// <summary>Native authorized dispatcher only. Protocol proves identity before any two-party topology is allocated.
    /// Takes wire ownership on entry. Failed admission drains provisional I/O before releasing it.</summary>
    public Task<ProtocolSessionOwner> AdmitConnectionAsync(ITransportConnection wire, PeerId? expectedPeer,
        ExecutionGeneration generation, bool incoming, CancellationToken token) =>
        AdmitConnectionAsync(wire, expectedPeer, generation, incoming, token, null);

    internal async Task<ProtocolSessionOwner> AdmitConnectionAsync(
        ITransportConnection wire,
        PeerId? expectedPeer,
        ExecutionGeneration generation,
        bool incoming,
        CancellationToken token,
        string? invitationPresentation,
        ProtocolAuthorizationMode? sasMode = null,
        ProtocolAuthorizationMode? pakeMode = null,
        ReadOnlyMemory<byte> pakeParameters = default,
        PakeSecretCode? pakeSecret = null)
    {
        byte[]? copiedSecret = pakeSecret is null ? null : pakeSecret.UseBytes(span => span.ToArray());
        var binding = new ProtocolAdmissionBinding(LocalPeer, expectedPeer, wire.Id, generation, incoming);
        ProtocolAdmissionUsage usage;
        try
        {
            usage = new ProtocolAdmissionUsage(
                wire,
                binding,
                invitationPresentation,
                sasMode,
                pakeMode,
                pakeParameters.IsEmpty ? null : pakeParameters.ToArray(),
                copiedSecret);
        }
        finally
        {
            if (copiedSecret is not null) CryptographicOperations.ZeroMemory(copiedSecret);
        }

        IProtocolAdmissionLease? admission = null;
        ConnectionLeasePool.ConnectionOwner? registered = null;
        ProtocolSessionOwner? opened = null;
        try
        {
            var profile = RequireAdmission(incoming || invitationPresentation is not null);
            token.ThrowIfCancellationRequested();
            var evidence = await profile.AdmitAsync(binding, usage, token).ConfigureAwait(false);
            if (evidence.Binding != binding) throw new InvalidDataException("Foreign admission handle grants no release authority");
            admission = evidence;
            token.ThrowIfCancellationRequested();
            if (admission.Binding != binding || !admission.IsCurrent || !PeerId.TryParse(admission.VerifiedPeer.Value, out _) ||
                admission.VerifiedPeer.Value.Any(char.IsControl) || admission.VerifiedPeer == LocalPeer ||
                (expectedPeer != null && admission.VerifiedPeer != expectedPeer))
                throw new InvalidDataException("Protocol admission identity/binding mismatch");
            await usage.QuiesceAsync().ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            if (!admission.IsCurrent) throw new InvalidDataException("Protocol admission revoked before binding");
            registered = connections.Register(admission.VerifiedPeer, wire);
            opened = await (_lifecycle ?? throw new ServiceAccessException(PluginFailureCode.Unavailable))
                .OpenAsync(registered, admission.VerifiedPeer, token, admission.BindSessionAsync).ConfigureAwait(false);
            await admission.CloseAsync(default).ConfigureAwait(false);
            admission = null;
            return opened;
        }
        catch (Exception opening)
        {
            var failures = new List<Exception> { opening };
            try { await usage.QuiesceAsync().ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            if (admission != null) try { await admission.CloseAsync(default).ConfigureAwait(false); } catch (Exception error) { failures.Add(error); }
            try
            {
                if (opened != null) await opened.CloseAsync(default).ConfigureAwait(false);
                else if (registered != null) await registered.RevokeAsync(new(PluginFailureCode.Unavailable, "Protocol admission failed"), default).ConfigureAwait(false);
                else await wire.CloseAsync(default).ConfigureAwait(false);
            }
            catch (Exception error) { failures.Add(error); }
            if (failures.Count > 1) throw new AggregateException(failures);
            throw;
        }
    }

    public IProtocolAdmissionControl RequireAdmission(bool qr = false)
    {
        var status = protocol?.GetSnapshot();
        bool Supports(string id) => status?.SupportedFeatures.Any(item =>
            item.CapabilityId.Value == id && item.ContractVersion == "0.1.0") == true;
        bool available = (qr && Supports("protocol.qr-admission")) ||
            (Supports("protocol.admission") && Supports("protocol.sessions"));
        if (protocol is not IProtocolAdmissionControl profile || status?.Failure != null || !available)
            throw new ProtocolCapabilityUnavailableException(status?.Failure?.Diagnostic ?? "APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
        return profile;
    }
}
