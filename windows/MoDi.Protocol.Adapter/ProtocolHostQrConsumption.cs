using System.Buffers.Binary;
using MoDi.App.Contracts.Connectivity;

namespace MoDi.Protocol.Adapter;

/// <summary>Converts a native QR consumption request into a receipt from its local invitation owner.</summary>
internal sealed class ProtocolHostQrConsumption(
    ProtocolHostIo io, Func<ProtocolHostQrConsumption.Request, CancellationToken, Task<bool>> consume)
{
    internal sealed class Request(ulong operation, PeerId peer, string invitationId, string attempt, string bindingDigest, ulong deadlineUs)
    {
        internal ulong Operation { get; } = operation;
        internal PeerId Peer { get; } = peer;
        internal string InvitationId { get; } = invitationId;
        internal string Attempt { get; } = attempt;
        internal string BindingDigest { get; } = bindingDigest;
        internal ulong DeadlineUs { get; } = deadlineUs;
    }

    internal static bool IsConsume(ReadOnlySpan<byte> output) => output.Length >= 42 && output[40] == 1 && output[41] == 2;

    internal async Task<ProtocolHostReceipt> CompleteAsync(byte[] output, ulong now, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var request = Read(output);
        bool accepted = now < request.DeadlineUs && await consume(request, token).ConfigureAwait(false);
        Span<byte> body = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64LittleEndian(body, request.Operation);
        body[8] = 1;
        BinaryPrimitives.WriteUInt16LittleEndian(body[9..], 1);
        body[11] = accepted ? (byte)1 : (byte)0;
        return new(io.Command(19, body));
    }

    private Request Read(ReadOnlySpan<byte> output)
    {
        if (output.Length != 146 || BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output[2..]) != 14 || !io.Owns(output.Slice(12, 16)) ||
            BinaryPrimitives.ReadUInt32LittleEndian(output[28..]) != 114 || !IsConsume(output))
            throw new InvalidDataException("Invalid native QR consumption request");
        ulong operation = BinaryPrimitives.ReadUInt64LittleEndian(output[32..]);
        ulong deadline = BinaryPrimitives.ReadUInt64LittleEndian(output[138..]);
        var peer = output.Slice(42, 32);
        var invitation = output.Slice(74, 16);
        var binding = output.Slice(90, 32);
        var attempt = output.Slice(122, 16);
        if (operation == 0 || deadline == 0 || peer.IndexOfAnyExcept((byte)0) < 0 ||
            invitation.IndexOfAnyExcept((byte)0) < 0 || binding.IndexOfAnyExcept((byte)0) < 0 ||
            attempt.IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Invalid native QR consumption scope");
        return new(operation, PeerId.Parse(Convert.ToHexStringLower(peer)), Convert.ToHexStringLower(invitation),
            Convert.ToHexStringLower(attempt), Convert.ToHexStringLower(binding), deadline);
    }
}
