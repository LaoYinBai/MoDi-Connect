using System.Buffers.Binary;

namespace MoDi.Protocol.Adapter;

internal sealed record ProtocolHostGrant(byte[] Authorization, ulong Revision, ulong DeadlineUs, byte[] PermissionDigest)
{
    internal bool SameAs(ProtocolHostGrant other) =>
        Authorization.AsSpan().SequenceEqual(other.Authorization) && Revision == other.Revision &&
        DeadlineUs == other.DeadlineUs && PermissionDigest.AsSpan().SequenceEqual(other.PermissionDigest);
    internal ProtocolHostGrant Copy() => new(Authorization.ToArray(), Revision, DeadlineUs, PermissionDigest.ToArray());
}

/// <summary>Maps native evidence to the host's policy boundary. No trust decisions are made here.</summary>
internal sealed class ProtocolHostAdmission
{
    private readonly ProtocolHostIo _io;
    private readonly byte[] _instance;

    internal ProtocolHostAdmission(ProtocolHostIo io, ReadOnlySpan<byte> instance)
    {
        if (instance.Length != 16) throw new ArgumentException("Invalid native owner", nameof(instance));
        _io = io;
        _instance = instance.ToArray();
    }

    internal bool Owns(ReadOnlySpan<byte> instance) => instance.SequenceEqual(_instance);

    internal sealed class Request(ProtocolHostAdmission owner, ulong operation, byte[] logical, byte[] peer,
        ushort algorithm, byte[] publicKey, byte entry, byte mode, byte[] binding, byte[] proof, ulong deadline,
        ProtocolHostGrant? grant)
    {
        internal ProtocolHostAdmission Owner { get; } = owner;
        internal ulong Operation { get; } = operation;
        internal ReadOnlyMemory<byte> LogicalSession { get; } = logical;
        internal ReadOnlyMemory<byte> RemotePeer { get; } = peer;
        internal ushort Algorithm { get; } = algorithm;
        internal ReadOnlyMemory<byte> PublicKey { get; } = publicKey;
        internal byte Entry { get; } = entry;
        internal byte Mode { get; } = mode;
        internal ReadOnlyMemory<byte> BindingDigest { get; } = binding;
        internal ReadOnlyMemory<byte> MechanismDigest { get; } = proof;
        internal ulong DeadlineUs { get; } = deadline;
        internal ProtocolHostGrant? Prepared => grant?.Copy();
    }

    internal Request Read(ReadOnlySpan<byte> output)
    {
        if (output.Length is < 232 or > 400 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output) != 1 ||
            BinaryPrimitives.ReadUInt16LittleEndian(output[2..]) != 3 ||
            !output.Slice(12, 16).SequenceEqual(_instance) ||
            BinaryPrimitives.ReadUInt32LittleEndian(output[28..]) != output.Length - 32)
            throw new InvalidDataException("Invalid native admission envelope");
        ulong operation = BinaryPrimitives.ReadUInt64LittleEndian(output[32..]);
        int kind = output[40];
        ushort algorithm = BinaryPrimitives.ReadUInt16LittleEndian(output[89..]);
        int keyBytes = BinaryPrimitives.ReadUInt16LittleEndian(output[91..]);
        if (operation == 0 || kind is < 1 or > 2 || algorithm == 0 || keyBytes is < 1 or > 64 ||
            output.Length != 231 + keyBytes || output.Slice(41, 16).IndexOfAnyExcept((byte)0) < 0 ||
            output.Slice(57, 32).IndexOfAnyExcept((byte)0) < 0)
            throw new InvalidDataException("Invalid native admission scope");
        var fields = output[(93 + keyBytes)..];
        byte entry = fields[0], mode = fields[1];
        ulong deadline = BinaryPrimitives.ReadUInt64LittleEndian(fields[66..]);
        ulong revision = BinaryPrimitives.ReadUInt64LittleEndian(fields[90..]);
        ulong grantDeadline = BinaryPrimitives.ReadUInt64LittleEndian(fields[98..]);
        if (entry is < 1 or > 4 || mode is < 1 or > 2 || deadline == 0)
            throw new InvalidDataException("Invalid native admission evidence");
        ProtocolHostGrant? prepared = null;
        if (kind == 1)
        {
            if (fields[74..].IndexOfAnyExcept((byte)0) >= 0)
                throw new InvalidDataException("Evaluation cannot carry a prepared grant");
        }
        else
        {
            if (revision == 0 || grantDeadline == 0 || fields.Slice(74, 16).IndexOfAnyExcept((byte)0) < 0)
                throw new InvalidDataException("Commit is missing the prepared grant");
            prepared = new(fields.Slice(74, 16).ToArray(), revision, grantDeadline, fields[106..].ToArray());
        }
        return new(this, operation, output.Slice(41, 16).ToArray(), output.Slice(57, 32).ToArray(),
            algorithm, output.Slice(93, keyBytes).ToArray(), entry, mode, fields.Slice(2, 32).ToArray(),
            fields.Slice(34, 32).ToArray(), deadline, prepared);
    }

    internal byte[] Approve(Request request, ProtocolHostGrant grant, ulong now)
    {
        if (!ReferenceEquals(request.Owner, this) || now >= request.DeadlineUs ||
            grant.Authorization.Length != 16 || grant.Authorization.AsSpan().IndexOfAnyExcept((byte)0) < 0 ||
            grant.Revision == 0 || grant.PermissionDigest.Length != 32 || now >= grant.DeadlineUs ||
            request.Prepared?.SameAs(grant) == false)
            throw new ArgumentException("Admission approval is expired or does not match the prepared grant");
        var body = new byte[106];
        BinaryPrimitives.WriteUInt64LittleEndian(body, request.Operation);
        grant.Authorization.CopyTo(body, 9);
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(25), grant.Revision);
        body[33] = request.Mode;
        BinaryPrimitives.WriteUInt64LittleEndian(body.AsSpan(34), grant.DeadlineUs);
        grant.PermissionDigest.CopyTo(body, 42);
        request.MechanismDigest.Span.CopyTo(body.AsSpan(74));
        return _io.Command(9, body);
    }

    internal byte[] Decline(Request request, byte outcome)
    {
        if (!ReferenceEquals(request.Owner, this) || outcome is < 1 or > 4)
            throw new ArgumentException("Invalid admission result");
        var body = new byte[106];
        BinaryPrimitives.WriteUInt64LittleEndian(body, request.Operation);
        body[8] = outcome;
        return _io.Command(9, body);
    }
}
