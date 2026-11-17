using System.Diagnostics;
using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.State;
using Xunit;
using Candidate = MoDi.Protocol;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    [Fact]
    public async Task Candidate_host_drives_both_identities_through_local_confirmation_and_exact_admission()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-admission-");
        try
        {
            string left = Path.Combine(root.FullName, "left");
            string right = Path.Combine(root.FullName, "right");
            using (var a = NextCoreStateStore.Open(left))
            using (var b = NextCoreStateStore.Open(right))
                await DriveAdmissionAsync(a, b);
            foreach (string path in new[] { left, right })
            {
                using var reopened = NextCoreStateStore.Open(path);
                Assert.True(Assert.Single(reopened.GetSnapshot().Admissions!).Confirmed);
                Assert.Empty(reopened.GetSnapshot().Peers);
            }
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task DriveAdmissionAsync(NextCoreStateStore left, NextCoreStateStore right)
    {
        var a = new AdmissionPeer(81, 0, left);
        var b = new AdmissionPeer(82, 1, right);
        await a.StartAsync();
        await b.StartAsync();
        ulong now = 1;
        async Task UntilAsync(Func<bool> condition)
        {
            for (int turn = 0; turn < 64 && !condition(); turn++, now++)
            {
                await a.TurnAsync(b, now);
                await b.TurnAsync(a, now);
            }
            Assert.True(condition());
        }
        await UntilAsync(() => a.Consent is not null && b.Consent is not null);
        Assert.Equal(a.Consent!.Digits, b.Consent!.Digits);
        Assert.Equal(b.Peer, a.Consent.Peer);
        Assert.Equal(a.Peer, b.Consent.Peer);
        Assert.Null(a.State.VerifiedPeer);
        Assert.Null(b.State.VerifiedPeer);
        await a.ConfirmAsync(now);
        await b.ConfirmAsync(now);
        await UntilAsync(() => a.State.VerifiedPeer is not null && b.State.VerifiedPeer is not null);
        Assert.Equal(b.Peer, a.State.VerifiedPeer);
        Assert.Equal(a.Peer, b.State.VerifiedPeer);
        Assert.Equal(ProtocolAuthorizationMode.LongTerm, a.State.AuthorizationMode);
        Assert.Equal(1, a.Commits);
        Assert.Equal(1, b.Commits);
        await a.StopAsync(now);
        await b.StopAsync(now);
    }

    private sealed class AdmissionPeer
    {
        private readonly Queue<byte[]> _outbound = new();
        private readonly ProtocolHostIo _io;
        private readonly ProtocolHostDriver _driver;
        private readonly ProtocolHostConfirmation _confirmation;
        private readonly ProtocolHostAdmissionFlow _admission;
        private readonly Candidate.ProtocolSession _native;
        private readonly byte[] _instance;
        private ulong _now;
        internal PeerId Peer { get; }
        internal ProtocolHostSessionState State { get; }
        internal ProtocolHostConfirmation.Request? Consent { get; private set; }
        internal int Commits { get; private set; }
        private int _releases;
        private bool _consented;

        internal AdmissionPeer(byte id, byte role, NextCoreStateStore store)
        {
            _instance = Enumerable.Repeat(id, 16).ToArray();
            var publicKey = SignFixture(id, null);
            Assert.Equal(32, publicKey.Length);
            var verifyIdentity = Encode(writer =>
            {
                var domain = "MoDi/peer-id/1"u8;
                writer.Write(domain.Length); writer.Write(domain);
                writer.Write(2); writer.Write((ushort)1);
                writer.Write(publicKey.Length); writer.Write(publicKey);
            });
            byte[] peer = SHA256.HashData(verifyIdentity);
            Peer = PeerId.Parse(Convert.ToHexStringLower(peer));
            _native = Candidate.ProtocolSession.Create(Encode(writer =>
            {
                writer.Write((ushort)1); writer.Write(role); writer.Write((byte)2); writer.Write((byte)1);
                writer.Write(peer); writer.Write((byte)0);
                writer.Write(Enumerable.Repeat((byte)9, 16).ToArray());
                writer.Write(_instance);
                writer.Write((ushort)1); writer.Write(id);
                writer.Write((ushort)publicKey.Length); writer.Write(publicKey);
                writer.Write((ushort)0);
                writer.Write(_instance); writer.Write(1UL); writer.Write(_instance); writer.Write((ushort)0);
            }));
            _io = new(_instance, 1, 1, (bytes, _) =>
            {
                _outbound.Enqueue(bytes.ToArray());
                return Task.FromResult(new TransportSendReceipt(bytes.Length));
            }, _ => { _releases++; return Task.CompletedTask; });
            State = new(_instance);
            _admission = new(new(_io, _instance), State, request =>
                _consented && request.Entry == 2 && Consent?.Peer.Value == Convert.ToHexStringLower(request.RemotePeer.Span)
                    ? new(_instance, 2, ulong.MaxValue, new byte[32])
                    : null,
                request =>
                {
                    var prepared = request.Prepared!;
                    var pending = store.StageLongTermAdmission(new(
                        Convert.ToHexStringLower(_instance), Convert.ToHexStringLower(request.LogicalSession.Span),
                        Peer.Value, Convert.ToHexStringLower(request.RemotePeer.Span), request.Algorithm,
                        Convert.ToHexStringLower(request.PublicKey.Span), Convert.ToHexStringLower(request.BindingDigest.Span),
                        Convert.ToHexStringLower(request.MechanismDigest.Span), Convert.ToHexStringLower(prepared.Authorization),
                        checked((long)prepared.Revision), prepared.DeadlineUs.ToString("x16"),
                        Convert.ToHexStringLower(prepared.PermissionDigest), false));
                    Assert.False(Assert.Single(store.GetSnapshot().Admissions!).Confirmed);
                    return () =>
                    {
                        store.ConfirmLongTermAdmission(pending);
                        Commits++;
                    };
                });
            _confirmation = new(_io);
            var signer = new ProtocolHostSignature(_io, _instance, [id], (bytes, _) => Task.FromResult(SignFixture(id, bytes)));
            _driver = new(_io, signer, _native.TryPoll, (bytes, now) => (int)_native.DriveAsync(bytes, now, 1).Result.Status,
                () => _now, CompleteHostAsync);
        }

        private Task<ProtocolHostReceipt?> CompleteHostAsync(ushort opcode, byte[] output, ulong now, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (opcode == 4) Consent = _confirmation.Read(output);
            else if (opcode is 7 or 10 or 16) State.Observe(output);
            else if (opcode == 3) return Task.FromResult<ProtocolHostReceipt?>(_admission.Complete(output, now));
            else throw new InvalidDataException($"Unexpected candidate output {opcode}");
            return Task.FromResult<ProtocolHostReceipt?>(null);
        }

        internal async Task StartAsync() => Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(
            _io.AddPath(_instance, Guid.NewGuid(), new(TransportProviderId.Parse("community.test"), TransportDeliveryMode.Message, 1200),
                [1], _instance, 1), 0, 1)).Status);

        internal async Task TurnAsync(AdmissionPeer other, ulong now)
        {
            _now = now;
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, now, 1)).Status);
            while (other._outbound.TryPeek(out var record))
            {
                var result = await _native.DriveAsync(_io.Receive(record), now, 1);
                if (result.Status == Candidate.NativeStatus.Backpressure) break;
                Assert.Equal(Candidate.NativeStatus.Ok, result.Status);
                other._outbound.Dequeue();
            }
            Assert.False(await _driver.DrainAsync(32, default));
        }

        internal async Task ConfirmAsync(ulong now)
        {
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(_confirmation.Respond(Consent!, true, now), now, 1)).Status);
            _consented = true;
        }

        internal async Task StopAsync(ulong now)
        {
            _now = now;
            _native.Stop(now);
            Assert.False(await _driver.DrainAsync(32, default));
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, now, 1)).Status);
            Assert.False(await _driver.DrainAsync(32, default));
            Assert.Equal(ProtocolSessionPhase.Closed, State.Phase);
            Assert.Equal(1, _releases);
            await _native.DisposeAsync();
        }

        private static byte[] Encode(Action<BinaryWriter> write)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            write(writer);
            return buffer.ToArray();
        }

        private static byte[] SignFixture(byte id, ReadOnlyMemory<byte>? message)
        {
            // Only deterministic fixture keys enter this helper. Production has its own key-custody port.
            const string script = """
                const c=require('node:crypto');
                const seed=Buffer.alloc(32,Number(process.argv[1]));
                const key=c.createPrivateKey({key:Buffer.concat([Buffer.from('302e020100300506032b657004220420','hex'),seed]),format:'der',type:'pkcs8'});
                const value=process.argv[2]===undefined?c.createPublicKey(key).export({format:'der',type:'spki'}).subarray(-32):c.sign(null,Buffer.from(process.argv[2],'base64'),key);
                process.stdout.write(value.toString('hex'));
                """;
            var start = new ProcessStartInfo("node") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            start.ArgumentList.Add("-e");
            start.ArgumentList.Add(script);
            start.ArgumentList.Add(id.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (message.HasValue) start.ArgumentList.Add(Convert.ToBase64String(message.Value.Span));
            using var process = Process.Start(start) ?? throw new InvalidOperationException("Cannot start fixture signer");
            if (!process.WaitForExit(5_000))
            {
                process.Kill();
                throw new TimeoutException("Fixture signer did not exit");
            }
            Assert.Equal(0, process.ExitCode);
            return Convert.FromHexString(process.StandardOutput.ReadToEnd());
        }
    }
}
