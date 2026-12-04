using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostAdmissionTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Flow_never_submits_a_commit_for_unaccepted_or_changed_evidence(bool nativeAccepted)
    {
        byte[] owner = Enumerable.Repeat((byte)4, 16).ToArray();
        var io = new ProtocolHostIo(owner, 1, 1, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var flow = new ProtocolHostAdmissionFlow(new(io, owner), new(owner),
            _ => new(owner, 1, 30, new byte[32]),
            _ => throw new InvalidOperationException("Unexpected durable write"));

        byte[] Request(byte kind, byte peer)
        {
            using var data = new MemoryStream();
            using var body = new BinaryWriter(data);
            body.Write((ulong)kind); body.Write(kind);
            body.Write(owner); body.Write(Enumerable.Repeat(peer, 32).ToArray());
            body.Write((ushort)1); body.Write((ushort)32); body.Write(new byte[32]);
            body.Write((byte)2); body.Write((byte)1);
            body.Write(new byte[64]); body.Write(20UL);
            body.Write(kind == 2 ? owner : new byte[16]);
            body.Write(kind == 2 ? 1UL : 0);
            body.Write(kind == 2 ? 30UL : 0);
            body.Write(new byte[32]);
            return io.Command(3, data.ToArray());
        }

        var evaluated = flow.Complete(Request(1, 2), 1);
        Assert.Equal(0, evaluated.Command[40]);
        if (nativeAccepted) evaluated.Accepted!();
        var commit = flow.Complete(Request(2, nativeAccepted ? (byte)3 : (byte)2), 2);
        Assert.Equal(1, commit.Command[40]);
        Assert.Null(commit.Accepted);
    }

    [Fact]
    public void Prepared_commit_rejects_changed_permission_and_late_receipts()
    {
        byte[] instance = Enumerable.Repeat((byte)4, 16).ToArray();
        var io = new ProtocolHostIo(instance, 1, 1, (_, _) => throw new InvalidOperationException(), _ => Task.CompletedTask);
        var admission = new ProtocolHostAdmission(io, instance);
        using var data = new MemoryStream();
        using var body = new BinaryWriter(data);
        body.Write(7UL); body.Write((byte)2);
        body.Write(Enumerable.Repeat((byte)9, 16).ToArray());
        body.Write(Enumerable.Repeat((byte)2, 32).ToArray());
        body.Write((ushort)1); body.Write((ushort)32); body.Write(new byte[32]);
        body.Write((byte)2); body.Write((byte)1);
        body.Write(new byte[32]); body.Write(Enumerable.Repeat((byte)6, 32).ToArray());
        body.Write(20UL); body.Write(instance); body.Write(3UL); body.Write(30UL);
        body.Write(Enumerable.Repeat((byte)5, 32).ToArray());
        var request = admission.Read(io.Command(3, data.ToArray()));
        var grant = Assert.IsType<ProtocolHostGrant>(request.Prepared);
        var changed = grant with { PermissionDigest = new byte[32] };
        Assert.Throws<ArgumentException>(() => admission.Approve(request, changed, 1));
        Assert.Throws<ArgumentException>(() => admission.Approve(request, grant, 20));
        Assert.Throws<ArgumentException>(() => new ProtocolHostAdmission(io, instance).Approve(request, grant, 1));
        var valid = admission.Approve(request, grant, 1);
        Assert.Equal(9, valid[2]);
        Assert.Equal(0, valid[40]);
        Assert.All(valid[^32..], value => Assert.Equal(6, value));
        var denied = admission.Decline(request, 1);
        Assert.All(denied[41..], value => Assert.Equal(0, value));
    }

    [Fact]
    public void Session_configuration_encodes_explicit_grant_version_and_rejects_zero()
    {
        byte[] peer = Enumerable.Repeat((byte)1, 32).ToArray();
        byte[] remote = Enumerable.Repeat((byte)2, 32).ToArray();
        byte[] id = Enumerable.Repeat((byte)3, 16).ToArray();
        byte[] key = Enumerable.Repeat((byte)4, 32).ToArray();
        byte[] grant = Enumerable.Repeat((byte)5, 16).ToArray();

        Assert.Throws<ArgumentException>(() => ProtocolHostSessionConfiguration.Encode(
            false, 4, 1, peer, remote, id, id, id, key, key, grant, id, grantVersion: 0));

        byte[] encodedDefault = ProtocolHostSessionConfiguration.Encode(
            false, 4, 1, peer, remote, id, id, id, key, key, grant, id);
        byte[] encodedRevision = ProtocolHostSessionConfiguration.Encode(
            false, 4, 1, peer, remote, id, id, id, key, key, grant, id, grantVersion: 7UL);
        Assert.Equal(1UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(encodedDefault.AsSpan(encodedDefault.Length - 26, 8)));
        Assert.Equal(7UL, System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(encodedRevision.AsSpan(encodedRevision.Length - 26, 8)));
    }
}
