using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;

namespace MoDi.Protocol.Adapter;

/// <summary>Supplies scoped material and correlates durable consumption with the native QR admission.</summary>
internal sealed class ProtocolHostQrPairing(
    ProtocolHostIo io, string registration, PeerId? expectedPeer,
    Func<ProtocolHostPairingRequest, byte[]?> fetch,
    Func<ProtocolHostPairingRequest, bool>? consume,
    byte expectedMode = 1)
{
    private ProtocolHostPairingRequest? _fetched;
    private bool _consumed;

    internal static bool IsQr(ReadOnlySpan<byte> output) =>
        ProtocolHostPairingMaterial.Matches(output, 1, 1) || ProtocolHostPairingMaterial.Matches(output, 1, 2);

    internal ProtocolHostReceipt Complete(ReadOnlySpan<byte> output, ulong now)
    {
        byte kind = ProtocolHostPairingMaterial.Matches(output, 1, 1) ? (byte)1 : (byte)2;
        var request = ProtocolHostPairingMaterial.Read(io, output, 1, kind);
        bool allowed = now < request.DeadlineUs && request.RegistrationId == registration &&
            (expectedPeer is null || request.Peer == expectedPeer);

        if (kind == 1)
        {
            byte[]? material = allowed && _fetched is null ? fetch(request) : null;
            if (material is null)
                return new(ProtocolHostPairingMaterial.Reply(io, request.Operation, 1, []));
            try
            {
                return new(ProtocolHostPairingMaterial.Reply(io, request.Operation, 1, material),
                    () => _fetched = request, Sensitive: true);
            }
            finally { CryptographicOperations.ZeroMemory(material); }
        }

        bool accepted = allowed && !_consumed && _fetched is { } prior &&
            request.Operation != prior.Operation && request.Peer == prior.Peer &&
            request.Attempt == prior.Attempt && request.BindingDigest == prior.BindingDigest &&
            consume?.Invoke(request) == true;
        // A durable consume remains spent even if the native receipt is delayed or dropped.
        if (accepted) _consumed = true;
        return new(ProtocolHostPairingMaterial.Reply(io, request.Operation, 1, [accepted ? (byte)1 : (byte)0]));
    }

    internal bool MatchesAdmission(ProtocolHostAdmission.Request request) =>
        _fetched is { } prior && (consume is null || _consumed) && request.Entry == 1 && request.Mode == expectedMode &&
        prior.Peer.Value == Convert.ToHexStringLower(request.RemotePeer.Span) &&
        prior.BindingDigest == Convert.ToHexStringLower(request.BindingDigest.Span);
}
