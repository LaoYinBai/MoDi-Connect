using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Transports;
using Xunit;
using Candidate = MoDi.Protocol;

namespace MoDi.Protocol.Adapter.Tests;

public sealed class CandidateRecordReaderTests
{
    [Fact]
    public async Task Private_candidate_inspects_real_shared_records_without_authorizing_a_session()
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
        using var vectors = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(candidate, "lifecycle.json")));
        var record = Convert.FromHexString(vectors.RootElement.GetProperty("framingRecordHex").GetString()!);
        var nativeHint = Candidate.ProtocolSession.InspectRecord(record, stream: false);
        Assert.Equal(Candidate.NativeStatus.Ok, nativeHint.Status);
        Assert.Equal(4u, nativeHint.Kind);
        var routes = new ProtocolRecordRoutes<object>(2);
        var owner = new object();
        routes.Register(nativeHint.ContextAlias.Span, owner);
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
            yield return record[11..].Concat(record).ToArray();
        }
        var count = 0;
        await foreach (var item in reader.ReadAsync(Source(), default))
        {
            Assert.Equal(record, item);
            Assert.Same(owner, routes.Find(Candidate.ProtocolSession.InspectRecord(item, false).ContextAlias.Span));
            count++;
        }
        Assert.Equal(2, count);
    }
}
