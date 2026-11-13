using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Transports;
using Xunit;
using Candidate = MoDi.Protocol;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class CandidateRecordReaderTests
{
    private static readonly Lazy<bool> Verified = new(VerifyCandidate);

    [Fact]
    public async Task Private_native_owner_settles_partial_write_before_releasing_the_exact_usage()
    {
        Assert.True(Verified.Value);
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "lifecycle.json")));
        var config = Convert.FromHexString(vectors.RootElement.GetProperty("createHex").GetString()!);
        config[3] = 2; // SAS entry does not require the QR fixture's missing invitation.
        var stop = Convert.FromHexString(vectors.RootElement.GetProperty("stopHex").GetString()!);
        byte[] instance = stop[12..28];
        var usage = new PartialUsage();
        var session = Candidate.ProtocolSession.Create(config);
        var pump = new ProtocolHostIo(instance, 1, 2, usage.SendAsync, usage.ReleaseAsync);
        using var path = new MemoryStream();
        using (var writer = new BinaryWriter(path, System.Text.Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Enumerable.Repeat((byte)51, 16).ToArray());
            writer.Write(2UL);
            writer.Write(Enumerable.Repeat((byte)52, 16).ToArray());
            writer.Write((ushort)14);
            writer.Write("community.test"u8);
            writer.Write((byte)0);
            writer.Write(1200U);
            writer.Write((byte)3);
            writer.Write((ushort)1);
            writer.Write((byte)1);
            writer.Write(Enumerable.Repeat((byte)53, 16).ToArray());
            writer.Write(1UL);
            writer.Write(0U);
        }
        Assert.Equal(Candidate.NativeStatus.Ok,
            (await session.DriveAsync(pump.Command(2, path.ToArray()), 0, 1)).Status);
        int writeReceipts = 0;
        var signer = new ProtocolHostSignature(pump, instance, "unused"u8, (_, _) => throw new InvalidOperationException());
        var driver = new ProtocolHostDriver(pump, signer, session.TryPoll, (receipt, now) =>
        {
            if (receipt[2] == 11)
            {
                Assert.Equal(0, usage.Releases);
                Assert.Equal(1, receipt[48]);
                if (++writeReceipts == 1) return 5;
            }
            return (int)session.DriveAsync(receipt, now, 1).GetAwaiter().GetResult().Status;
        }, () => 1, (_, _, _, _) => Task.FromResult<byte[]?>(null));
        Assert.True(await driver.DrainAsync(32, default));
        Assert.Equal(0, usage.Releases);
        Assert.False(await driver.DrainAsync(32, default));
        Assert.Equal(2, writeReceipts);
        Assert.Equal(1, usage.Sends);
        Assert.Equal(1, usage.Releases);
        Assert.Equal(10u, session.GetSnapshot().Phase);
        await session.DisposeAsync();
    }

    private sealed class PartialUsage
    {
        internal int Sends, Releases;
        internal Task<TransportSendReceipt> SendAsync(ReadOnlyMemory<byte> data, CancellationToken token)
        {
            Sends++;
            return Task.FromResult(new TransportSendReceipt(data.Length - 1));
        }
        internal Task ReleaseAsync(CancellationToken token)
        {
            Releases++;
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task Private_candidate_inspects_real_shared_records_without_authorizing_a_session()
    {
        Assert.True(Verified.Value);
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "lifecycle.json")));
        var record = Convert.FromHexString(vectors.RootElement.GetProperty("framingRecordHex").GetString()!);
        var nativeHint = Candidate.ProtocolSession.InspectRecord(record, stream: false);
        Assert.Equal(Candidate.NativeStatus.Ok, nativeHint.Status);
        Assert.Equal(4u, nativeHint.Kind);
        var routes = new ProtocolRecordRoutes<object>(2);
        var owner = new object();
        var other = new object();
        var otherRecord = record.ToArray();
        otherRecord[8] ^= 1;
        var unrelated = record.ToArray();
        unrelated[8] ^= 2;
        routes.Register(nativeHint.ContextAlias.Span, owner);
        routes.Register(Candidate.ProtocolSession.InspectRecord(otherRecord, false).ContextAlias.Span, other);
        static ProtocolRecordHint Inspect(ReadOnlyMemory<byte> bytes, bool stream)
        {
            var hint = Candidate.ProtocolSession.InspectRecord(bytes.Span, stream);
            return new(hint.Status switch
            {
                Candidate.NativeStatus.Ok => ProtocolRecordStatus.Complete,
                Candidate.NativeStatus.WouldBlock => ProtocolRecordStatus.NeedMore,
                _ => ProtocolRecordStatus.Invalid
            }, checked((int)hint.Bytes));
        }
        var reader = new ProtocolRecordReader(TransportDeliveryMode.ByteStream, record.Length, Inspect);
        async IAsyncEnumerable<ReadOnlyMemory<byte>> Source()
        {
            await Task.Yield();
            yield return record.AsMemory(0, 11);
            yield return record[11..].Concat(unrelated).Concat(otherRecord).ToArray();
        }
        var count = 0;
        await foreach (var (target, item) in reader.RouteAsync(Source(), routes,
            bytes => Candidate.ProtocolSession.InspectRecord(bytes.Span, false).ContextAlias, default))
        {
            Assert.Equal(count == 0 ? record : otherRecord, item);
            Assert.Same(count == 0 ? owner : other, target);
            count++;
        }
        Assert.Equal(2, count);
    }

    private static bool VerifyCandidate()
    {
        var candidate = AppContext.BaseDirectory;
        using var manifest = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(candidate, "candidate-manifest.json")));
        var metadata = manifest.RootElement;
        Assert.Equal(1, metadata.GetProperty("apiVersion").GetInt32());
        Assert.Equal(1, metadata.GetProperty("abiVersion").GetInt32());
        Assert.False(metadata.GetProperty("sourceTreeDirty").GetBoolean());
        Assert.False(metadata.GetProperty("releaseApproved").GetBoolean());
        foreach (var file in new[] { "modi_protocol.dll", "lifecycle.json" })
        {
            var expected = metadata.GetProperty("files").EnumerateArray()
                .Single(entry => entry.GetProperty("file").GetString() == file);
            using var input = File.OpenRead(Path.Combine(candidate, file));
            Assert.Equal(expected.GetProperty("bytes").GetInt64(), input.Length);
            Assert.Equal(expected.GetProperty("sha256").GetString(), Convert.ToHexString(SHA256.HashData(input)));
        }
        NativeLibrary.SetDllImportResolver(typeof(Candidate.ProtocolSession).Assembly,
            (name, _, _) => name == "modi_protocol" ? NativeLibrary.Load(Path.Combine(candidate, "modi_protocol.dll")) : IntPtr.Zero);
        return true;
    }
}
