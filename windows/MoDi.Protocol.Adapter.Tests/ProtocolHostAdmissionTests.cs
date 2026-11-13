using Xunit;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class ProtocolHostAdmissionTests
{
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
}
