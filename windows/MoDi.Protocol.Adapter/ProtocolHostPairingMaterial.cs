using System.Buffers.Binary;
using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;

namespace MoDi.Protocol.Adapter;

internal sealed class ProtocolHostPairingRequest(ulong operation, PeerId peer, string registrationId, string attempt,
    string bindingDigest, ulong deadlineUs)
{
    internal ulong Operation { get; } = operation;
    internal PeerId Peer { get; } = peer;
    internal string RegistrationId { get; } = registrationId;
    internal string Attempt { get; } = attempt;
    internal string BindingDigest { get; } = bindingDigest;
    internal ulong DeadlineUs { get; } = deadlineUs;
}

internal static class ProtocolHostPairingMaterial
{
    internal static bool Matches(ReadOnlySpan<byte> output, byte method, byte kind) =>
        output.Length >= 42 && output[40] == method && output[41] == kind;

    internal static ProtocolHostPairingRequest Read(ProtocolHostIo io, ReadOnlySpan<byte> output, byte method, byte kind)
    {
        if (output.Length != 146 || BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output[2..]) != 14 || !io.Owns(output.Slice(12, 16)) ||
            BinaryPrimitives.ReadUInt32LittleEndian(output[28..]) != 114 || !Matches(output, method, kind))
            throw new InvalidDataException("Invalid native pairing material request");
        ulong operation = BinaryPrimitives.ReadUInt64LittleEndian(output[32..]);
        ulong deadline = BinaryPrimitives.ReadUInt64LittleEndian(output[138..]);
        var peer = output.Slice(42, 32);
        var registration = output.Slice(74, 16);
        var binding = output.Slice(90, 32);
        var attempt = output.Slice(122, 16);
        if (operation == 0 || deadline == 0 || peer.IndexOfAnyExcept((byte)0) < 0 ||
            registration.IndexOfAnyExcept((byte)0) < 0 || binding.IndexOfAnyExcept((byte)0) < 0 ||
            attempt.IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Invalid native pairing material scope");
        return new(operation, PeerId.Parse(Convert.ToHexStringLower(peer)), Convert.ToHexStringLower(registration),
            Convert.ToHexStringLower(attempt), Convert.ToHexStringLower(binding), deadline);
    }

    internal static byte[] Reply(ProtocolHostIo io, ulong operation, byte method, ReadOnlySpan<byte> material)
    {
        if (material.Length > 4_104) throw new ArgumentException("Pairing material exceeds its budget");
        Span<byte> body = stackalloc byte[11 + material.Length];
        try
        {
            BinaryPrimitives.WriteUInt64LittleEndian(body, operation);
            body[8] = method;
            BinaryPrimitives.WriteUInt16LittleEndian(body[9..], (ushort)material.Length);
            material.CopyTo(body[11..]);
            return io.Command(19, body);
        }
        finally { CryptographicOperations.ZeroMemory(body); }
    }
}
