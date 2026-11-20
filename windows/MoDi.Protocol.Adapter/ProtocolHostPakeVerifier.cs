using System.Buffers.Binary;
using System.Security.Cryptography;

namespace MoDi.Protocol.Adapter;

/// <summary>Supplies verifier setup through the local owner that reserves and borrows the credential.</summary>
internal sealed class ProtocolHostPakeVerifier
{
    private readonly ProtocolHostIo _io;
    private readonly byte[] _parameters;
    private readonly string _registration;
    private readonly string _parametersDigest;
    private readonly Func<ProtocolHostPairingRequest, string, Action<ReadOnlyMemory<byte>>, bool> _use;

    internal ProtocolHostPakeVerifier(ProtocolHostIo io, ReadOnlySpan<byte> parameters,
        Func<ProtocolHostPairingRequest, string, Action<ReadOnlyMemory<byte>>, bool> use)
    {
        if (parameters.Length is < 46 or > 301 || parameters[..16].IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("Invalid registered PAKE parameters", nameof(parameters));
        _io = io;
        _parameters = parameters.ToArray();
        _registration = Convert.ToHexStringLower(_parameters.AsSpan(0, 16));
        _parametersDigest = Convert.ToHexStringLower(SHA256.HashData(_parameters));
        _use = use;
    }

    internal static bool IsSetup(ReadOnlySpan<byte> output) => ProtocolHostPairingMaterial.Matches(output, 3, 1);

    internal ProtocolHostReceipt Complete(byte[] output, ulong now, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var request = ProtocolHostPairingMaterial.Read(_io, output, 3, 1);
        byte[]? prepared = null;
        bool borrowing = true;
        try
        {
            if (now < request.DeadlineUs && request.RegistrationId == _registration)
            {
                bool allowed = _use(request, _parametersDigest, record =>
                {
                    if (!borrowing || prepared is not null) throw new InvalidOperationException("Unexpected PAKE verifier material");
                    prepared = Prepare(request.Operation, record.Span);
                });
                borrowing = false;
                if (allowed != (prepared is not null)) throw new InvalidOperationException("Inconsistent PAKE verifier decision");
                if (prepared is not null)
                {
                    var receipt = new ProtocolHostReceipt(prepared, Sensitive: true);
                    prepared = null;
                    return receipt;
                }
            }
            return new(ProtocolHostPairingMaterial.Reply(_io, request.Operation, 3, []));
        }
        finally
        {
            borrowing = false;
            if (prepared is not null) CryptographicOperations.ZeroMemory(prepared);
        }
    }

    private byte[] Prepare(ulong operation, ReadOnlySpan<byte> record)
    {
        if (record.Length != 97) throw new InvalidDataException("Invalid PAKE verifier record length");
        Span<byte> material = stackalloc byte[5 + _parameters.Length + record.Length];
        try
        {
            material[0] = 2;
            BinaryPrimitives.WriteUInt16LittleEndian(material[1..], (ushort)_parameters.Length);
            _parameters.CopyTo(material[3..]);
            BinaryPrimitives.WriteUInt16LittleEndian(material[(3 + _parameters.Length)..], (ushort)record.Length);
            record.CopyTo(material[(5 + _parameters.Length)..]);
            return ProtocolHostPairingMaterial.Reply(_io, operation, 3, material);
        }
        finally { CryptographicOperations.ZeroMemory(material); }
    }
}
