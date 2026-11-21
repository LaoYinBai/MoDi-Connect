using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.App.Contracts.Transports;
using MoDi.Desktop.Platform.Runtime;
using MoDi.Desktop.Platform.Storage;
using MoDi.State;
using Xunit;
using Candidate = MoDi.Protocol;

namespace MoDi.Protocol.Adapter.Tests;

public sealed partial class CandidateRecordReaderTests
{
    [Fact]
    public async Task Candidate_pake_precharges_and_uses_the_protected_registered_verifier()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-pake-");
        try
        {
            string left = Path.Combine(root.FullName, "left");
            string right = Path.Combine(root.FullName, "right");
            var first = OpenIdentity(left);
            var second = OpenIdentity(right);
            using var a = OpenBound(left, first);
            using var b = OpenBound(right, second);
            using var input = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "pake-verifier-vector.json"));
            using var vector = JsonDocument.Parse(input);
            Assert.True(vector.RootElement.GetProperty("synthetic").GetBoolean());
            byte[] Field(string name) => Convert.FromHexString(vector.RootElement.GetProperty(name).GetString()!);
            byte[] parameters = Field("parametersHex");
            byte[] record = Field("verifierHex");
            string registration = Convert.ToHexStringLower(parameters.AsSpan(0, 16));
            b.StorePakeVerifierRecord(registration, Convert.ToHexStringLower(SHA256.HashData(parameters)), record, WindowsIdentityProtection.Protect);
            CryptographicOperations.ZeroMemory(record);
            string window = b.BeginPakeVerification(registration, CandidatePakeMaterial.Now, CandidatePakeMaterial.Now + 100, 1);
            var setup = new CandidatePakeMaterial(a.GetSnapshot().LocalPeer, b.GetSnapshot().LocalPeer, parameters, Field("passwordHex"), window);
            await DriveAdmissionAsync(a, b, first, second, pake: setup);
            Assert.False(b.TryReservePakeAttempt(registration, window, new('7', 32), CandidatePakeMaterial.Now + 1));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Candidate_qr_uses_the_durable_consume_owner_and_no_sas_confirmation()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-qr-");
        try
        {
            string left = Path.Combine(root.FullName, "left");
            string right = Path.Combine(root.FullName, "right");
            var leftIdentity = OpenIdentity(left);
            var rightIdentity = OpenIdentity(right);
            using var a = OpenBound(left, leftIdentity);
            using var b = OpenBound(right, rightIdentity);
            var material = new CandidateQrMaterial(a.GetSnapshot().LocalPeer, b.GetSnapshot().LocalPeer,
                rightIdentity.ReadPublicKey());
            var preview = Candidate.ProtocolSession.InspectInvitationPresentation(
                material.EncodePresentation(), CandidateQrMaterial.Now, 100);
            Assert.Equal(b.GetSnapshot().LocalPeer, Convert.ToHexStringLower(preview.TargetPeer.Span));
            Assert.Equal(rightIdentity.ReadPublicKey(), preview.IdentityKey.ToArray());
            Assert.Equal(material.InvitationId, preview.InvitationId.ToArray());
            Assert.Equal((ulong)CandidateQrMaterial.Expires, preview.ExpiresUnixSeconds);
            await DriveAdmissionAsync(a, b, leftIdentity, rightIdentity, qr: material);
            Assert.False(File.Exists(Path.Combine(left, "nextcore2", "qr-consumption.bin")));
            Assert.True(File.Exists(Path.Combine(right, "nextcore2", "qr-consumption.bin")));
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Candidate_host_drives_both_identities_through_local_confirmation_and_exact_admission()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-admission-");
        try
        {
            string left = Path.Combine(root.FullName, "left");
            string right = Path.Combine(root.FullName, "right");
            var leftIdentity = OpenIdentity(left);
            var rightIdentity = OpenIdentity(right);
            Assert.Throws<ArgumentException>(() => OpenBound(left, rightIdentity));
            using (var a = OpenBound(left, leftIdentity))
            using (var b = OpenBound(right, rightIdentity))
                await DriveAdmissionAsync(a, b, leftIdentity, rightIdentity);
            foreach (var (path, identity) in new[] { (left, leftIdentity), (right, rightIdentity) })
            {
                Assert.Throws<InvalidDataException>(() => NextCoreStateStore.Open(path));
                using var reopened = OpenBound(path, identity);
                var saved = reopened.GetSnapshot();
                var admission = Assert.Single(saved.Admissions!);
                Assert.Equal(saved.LocalPeer, admission.LocalPeer);
                Assert.True(admission.Confirmed);
                Assert.Empty(saved.Peers);
                Assert.Throws<ArgumentException>(() => reopened.StageLongTermAdmission(admission with
                {
                    LocalPeer = new('f', 64), Confirmed = false, Instance = new('f', 32), Authorization = new('f', 32)
                }));
                Assert.Throws<ArgumentException>(() => reopened.StageLongTermAdmission(admission with
                {
                    RemotePeer = new('f', 64), Confirmed = false, Instance = new('e', 32), Authorization = new('e', 32)
                }));
            }
        }
        finally { root.Delete(recursive: true); }
    }

    [Fact]
    public async Task Candidate_reconnect_starts_temporary_expiry_and_withdraws_the_exact_live_grant()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-recovery-");
        try
        {
            string left = Path.Combine(root.FullName, "left");
            string right = Path.Combine(root.FullName, "right");
            var leftIdentity = OpenIdentity(left);
            var rightIdentity = OpenIdentity(right);
            using var a = OpenBound(left, leftIdentity);
            using var b = OpenBound(right, rightIdentity);
            await DriveAdmissionAsync(a, b, leftIdentity, rightIdentity, temporary: true);
            Assert.Empty(a.GetSnapshot().Admissions ?? []);
            Assert.Empty(b.GetSnapshot().Admissions ?? []);
        }
        finally { root.Delete(recursive: true); }
    }

    private static NextCoreStateStore OpenBound(string path, ProtectedLocalIdentity identity) =>
        NextCoreStateStore.OpenBound(path, identity, key => Candidate.HostIdentityCrypto.InitialPeerId(key));

    [Fact]
    public async Task Candidate_live_session_loses_admission_when_the_durable_peer_is_revoked()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-revoke-");
        try
        {
            string left = Path.Combine(root.FullName, "left");
            string right = Path.Combine(root.FullName, "right");
            var leftIdentity = OpenIdentity(left);
            var rightIdentity = OpenIdentity(right);
            var leftRoot = OpenIdentity(left, trustDomainRoot: true);
            using var a = NextCoreStateStore.OpenBound(left, leftIdentity, key => Candidate.HostIdentityCrypto.InitialPeerId(key),
                leftRoot, (key, message, signature) => Candidate.HostIdentityCrypto.Verify(key, message, signature));
            using var b = OpenBound(right, rightIdentity);
            a.CreateFirstTrustDomain();
            await DriveAdmissionAsync(a, b, leftIdentity, rightIdentity, revoke: true, leftRoot: leftRoot);
            Assert.Empty(a.GetSnapshot().Admissions!);
            Assert.Equal(RememberedPeerPolicy.Revoked, Assert.Single(a.GetSnapshot().Peers).Policy);
            Assert.True(Assert.Single(b.GetSnapshot().Admissions!).Confirmed);
        }
        finally { root.Delete(recursive: true); }
    }

    private static async Task DriveAdmissionAsync(NextCoreStateStore left, NextCoreStateStore right,
        ProtectedLocalIdentity leftIdentity, ProtectedLocalIdentity rightIdentity, bool temporary = false, bool revoke = false,
        ProtectedLocalIdentity? leftRoot = null, CandidateQrMaterial? qr = null, CandidatePakeMaterial? pake = null)
    {
        ulong now = checked((ulong)WindowsProtocolClock.NowUs());
        var a = new AdmissionPeer(81, 0, left, leftIdentity, temporary, leftRoot, qr, pake);
        await a.StartAsync(now);
        var incoming = await a.InspectPendingOfferAsync(now);
        Assert.Equal(Candidate.NativeStatus.Ok, incoming.Status);
        Assert.Equal(qr is not null ? (byte)1 : pake is not null ? (byte)3 : (byte)2, incoming.Entry);
        Assert.Equal(temporary ? (byte)2 : (byte)1, incoming.Mode);
        Assert.Equal(qr?.InvitationId ?? pake?.Registration ?? new byte[16], incoming.Invitation.ToArray());
        var b = new AdmissionPeer(82, 1, right, rightIdentity, temporary, qr: qr, pake: pake);
        Assert.Null(b.State.VerifiedPeer);
        await b.StartAsync(now);
        now++;
        async Task UntilAsync(Func<bool> condition)
        {
            for (int turn = 0; turn < 64 && !condition(); turn++, now++)
            {
                await a.TurnAsync(b, now);
                await b.TurnAsync(a, now);
            }
            Assert.True(condition());
        }
        if (qr is null && pake is null)
        {
            await UntilAsync(() => a.Consent is not null && b.Consent is not null);
            Assert.Equal(a.Consent!.Digits, b.Consent!.Digits);
            Assert.Equal(b.Peer, a.Consent.Peer);
            Assert.Equal(a.Peer, b.Consent.Peer);
            Assert.Null(a.State.VerifiedPeer);
            Assert.Null(b.State.VerifiedPeer);
            await a.ConfirmAsync(now);
            await b.ConfirmAsync(now);
        }
        await UntilAsync(() => a.State.VerifiedPeer is not null && b.State.VerifiedPeer is not null);
        if (qr is not null || pake is not null)
        {
            Assert.Null(a.Consent);
            Assert.Null(b.Consent);
        }
        Assert.Equal(b.Peer, a.State.VerifiedPeer);
        Assert.Equal(a.Peer, b.State.VerifiedPeer);
        Assert.Equal(temporary ? ProtocolAuthorizationMode.Temporary : ProtocolAuthorizationMode.LongTerm, a.State.AuthorizationMode);
        Assert.Equal(temporary ? 0 : 1, a.Commits);
        Assert.Equal(temporary ? 0 : 1, b.Commits);
        if (revoke)
        {
            left.Revoke(b.Peer);
            Assert.Equal(ProtocolSessionPhase.Revoked, a.State.Phase);
            Assert.Null(a.State.VerifiedPeer);
            Assert.Equal(a.Peer, b.State.VerifiedPeer);
            await a.DrainRevocationAsync(now);
        }
        if (temporary)
        {
            await a.TurnAsync(b, now);
            await b.TurnAsync(a, now);
            await a.LosePathAsync(++now);
            await b.LosePathAsync(now);
            Assert.Null(a.Deadline);
            Assert.Null(b.Deadline);
            await a.BeginRecoveryAsync(b, ++now);
            await b.BeginRecoveryAsync(a, now);
            await UntilAsync(() => a.State.VerifiedPeer is not null && b.State.VerifiedPeer is not null);
            Assert.NotNull(a.Deadline);
            Assert.NotNull(b.Deadline);
            Assert.InRange(a.Deadline.Value - TemporaryAuthorization.WindowUs, 1, checked((long)now));
            Assert.InRange(b.Deadline.Value - TemporaryAuthorization.WindowUs, 1, checked((long)now));
            (long leftDeadline, long rightDeadline) = (a.Deadline.Value, b.Deadline.Value);
            await a.TurnAsync(b, now);
            await b.TurnAsync(a, now);
            await a.LosePathAsync(++now);
            await b.LosePathAsync(now);
            await a.BeginRecoveryAsync(b, ++now);
            await b.BeginRecoveryAsync(a, now);
            await UntilAsync(() => a.State.VerifiedPeer is not null && b.State.VerifiedPeer is not null);
            Assert.Equal(leftDeadline, a.Deadline);
            Assert.Equal(rightDeadline, b.Deadline);
            now = checked((ulong)Math.Max(a.Deadline.Value, b.Deadline.Value));
            await a.ExpireAsync(checked((ulong)a.Deadline.Value));
            await b.ExpireAsync(checked((ulong)b.Deadline.Value));
        }
        await a.StopAsync(now);
        await b.StopAsync(now);
    }

    private sealed class CandidatePakeMaterial(string initiator, string responder, byte[] parameters, byte[] password, string window)
    {
        internal const long Now = 1_900;
        internal byte[] Registration { get; } = parameters[..16];
        internal byte[] Parameters { get; } = parameters;
        internal byte[] Password { get; } = password;
        internal string Window { get; } = window;
        internal string ExpectedPeer(byte role) => role == 0 ? responder : initiator;

        internal byte[] ProverSetup() => AdmissionPeer.Encode(writer =>
        {
            writer.Write((byte)1);
            writer.Write((ushort)Parameters.Length);
            writer.Write(Parameters);
            writer.Write((ushort)0);
        });
    }

    private sealed class CandidateQrMaterial(string initiator, string responder, byte[] publicKey)
    {
        internal const long Now = 1_900, Expires = 2_000;
        internal byte[] InvitationId { get; } = Enumerable.Repeat((byte)5, 16).ToArray();
        internal string ExpectedPeer(byte role) => role == 0 ? responder : initiator;

        internal string EncodePresentation() => "modi://pair/1/" +
            Convert.ToBase64String(EncodeMaterial().AsSpan(sizeof(long))).TrimEnd('=').Replace('+', '-').Replace('/', '_');

        internal byte[] EncodeMaterial() => AdmissionPeer.Encode(writer =>
        {
            // Synthetic capability in the same canonical format as the Rust QR fixture.
            writer.Write(Now);
            writer.Write((byte)1);
            writer.Write(Convert.FromHexString(responder));
            writer.Write((ushort)1);
            writer.Write((ushort)publicKey.Length);
            writer.Write(publicKey);
            writer.Write(InvitationId);
            writer.Write(Enumerable.Repeat((byte)6, 32).ToArray());
            writer.Write(Expires);
            writer.Write((byte)1);
            writer.Write((byte)0);
        });
    }

    private sealed partial class AdmissionPeer
    {
        private readonly Queue<byte[]> _outbound = new();
        private readonly ProtocolHostIo _io;
        private ProtocolHostIo? _recoveryIo;
        private readonly ProtocolHostDriver _driver;
        private readonly ProtocolHostConfirmation _confirmation;
        private readonly ProtocolHostAdmissionFlow _admission;
        private readonly Candidate.ProtocolSession _native;
        private readonly byte[] _instance;
        private readonly byte _id;
        private readonly CandidateQrMaterial? _qr;
        private readonly CandidatePakeMaterial? _pake;
        private readonly string? _expectedPairingPeer;
        private readonly byte _entry;
        private uint _activeAlias = 1;
        private byte[]? _primaryPath;
        private TemporaryAuthorization? _temporary;
        private ulong _now;
        internal PeerId Peer { get; }
        internal ProtocolHostSessionState State { get; }
        internal ProtocolHostConfirmation.Request? Consent { get; private set; }
        internal int Commits { get; private set; }
        internal long? Deadline => _temporary?.DeadlineUs;
        private int _releases;
        private bool _consented;

        internal AdmissionPeer(byte id, byte role, NextCoreStateStore store, ProtectedLocalIdentity identity, bool temporary,
            ProtectedLocalIdentity? domainRoot = null, CandidateQrMaterial? qr = null, CandidatePakeMaterial? pake = null,
            ProtocolUsageHandoff? physicalUsage = null)
        {
            _id = id;
            _role = role;
            _qr = qr;
            _pake = role == 0 ? pake : null;
            _expectedPairingPeer = qr?.ExpectedPeer(role) ?? pake?.ExpectedPeer(role);
            _entry = qr is not null ? (byte)1 : pake is not null ? (byte)3 : (byte)2;
            byte[]? registration = qr?.InvitationId ?? pake?.Registration;
            _instance = Enumerable.Repeat(id, 16).ToArray();
            byte[] publicKey = identity.ReadPublicKey();
            Assert.Equal(32, publicKey.Length);
            byte[] peer = Candidate.HostIdentityCrypto.InitialPeerId(publicKey);
            Peer = PeerId.Parse(Convert.ToHexStringLower(peer));
            Assert.Equal(store.GetSnapshot().LocalPeer, Peer.Value);
            _native = Candidate.ProtocolSession.Create(Encode(writer =>
            {
                writer.Write((ushort)1); writer.Write(role); writer.Write(_entry);
                writer.Write(temporary ? (byte)2 : (byte)1);
                writer.Write(peer); writer.Write(_expectedPairingPeer is null ? (byte)0 : (byte)1);
                if (_expectedPairingPeer is not null) writer.Write(Convert.FromHexString(_expectedPairingPeer));
                writer.Write(Enumerable.Repeat((byte)9, 16).ToArray());
                writer.Write(_instance);
                writer.Write((ushort)1); writer.Write(id);
                writer.Write((ushort)publicKey.Length); writer.Write(publicKey);
                writer.Write((ushort)(registration?.Length ?? 0));
                if (registration is not null) writer.Write(registration);
                writer.Write(_instance); writer.Write(1UL); writer.Write(_instance); writer.Write((ushort)0);
            }));
            _io = new(_instance, 1, 1, physicalUsage is not null ? physicalUsage.SendAsync : (bytes, _) =>
            {
                _outbound.Enqueue(bytes.ToArray());
                return Task.FromResult(new TransportSendReceipt(bytes.Length));
            }, async _ =>
            {
                _releases++;
                if (physicalUsage is not null) await physicalUsage.ReleaseAsync();
            });
            State = new(_instance);
            _admission = new(new(_io, _instance), State, request =>
                (request.Entry == 2 && _consented && Consent?.Peer.Value == Convert.ToHexStringLower(request.RemotePeer.Span) ||
                    _entry is 1 or 3 && request.Entry == _entry && _expectedPairingPeer == Convert.ToHexStringLower(request.RemotePeer.Span))
                    ? new(_instance, 2, ulong.MaxValue, new byte[32])
                    : null,
                request =>
                {
                    var prepared = request.Prepared!;
                    var record = new StoredAdmission(
                        Convert.ToHexStringLower(_instance), Convert.ToHexStringLower(request.LogicalSession.Span),
                        Peer.Value, Convert.ToHexStringLower(request.RemotePeer.Span), request.Algorithm,
                        Convert.ToHexStringLower(request.PublicKey.Span), Convert.ToHexStringLower(request.BindingDigest.Span),
                        Convert.ToHexStringLower(request.MechanismDigest.Span), Convert.ToHexStringLower(prepared.Authorization),
                        checked((long)prepared.Revision), prepared.DeadlineUs.ToString("x16"),
                        Convert.ToHexStringLower(prepared.PermissionDigest), false);
                    var pending = domainRoot is null ? store.StageLongTermAdmission(record) :
                        store.StageDomainAdmission(record, domainRoot.Sign(domainRoot.ReadPublicKey(), store.GetDomainEnrollmentMessage(record)));
                    Assert.False(Assert.Single(store.GetSnapshot().Admissions!).Confirmed);
                    Assert.False(store.IsCurrentConfirmedAdmission(pending));
                    return () =>
                    {
                        store.ConfirmLongTermAdmission(pending);
                        State.BindLongTermAuthority(() => store.IsCurrentConfirmedAdmission(pending));
                        Commits++;
                    };
                });
            _confirmation = new(_io);
            var qrConsumption = qr is null || role != 1 ? null : new ProtocolHostQrConsumption(_io, (request, _) =>
                Task.FromResult(request.Peer.Value == _expectedPairingPeer && request.RegistrationId == Convert.ToHexStringLower(qr.InvitationId) &&
                    store.TryConsumeQrInvitation(new(request.RegistrationId, request.Peer.Value, request.Attempt,
                        request.BindingDigest, 1, CandidateQrMaterial.Expires), CandidateQrMaterial.Now)));
            var pakeVerifier = pake is null || role != 1 ? null : new ProtocolHostPakeVerifier(_io, pake.Parameters,
                (request, digest, use) => request.Peer.Value == _expectedPairingPeer &&
                    store.WithPakeVerifierRecord(request.RegistrationId, digest, pake.Window, request.Attempt,
                        CandidatePakeMaterial.Now, WindowsIdentityProtection.Unprotect, use));
            var signer = new ProtocolHostSignature(_io, _instance, [id], (bytes, _) => Task.FromResult(identity.Sign(publicKey, bytes)));
            _driver = new(_io, signer, _native.TryPoll, (bytes, now) => (int)_native.DriveAsync(bytes, now, 1).Result.Status,
                () => _now, CompleteHostAsync, (alias, generation) => alias == _activeAlias && generation == alias ? _recoveryIo : null,
                () => State.MaintainAuthority(_io, _now), qrConsumption, pakeVerifier);
        }

        private Task<ProtocolHostReceipt?> CompleteHostAsync(ushort opcode, byte[] output, ulong now, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (opcode == 4) Consent = _confirmation.Read(output);
            else if (opcode is 7 or 10 or 16 or 17)
            {
                if (opcode == 16 && BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(32)) == _activeAlias && output[76] == 4)
                    _primaryPath = output[32..52];
                State.Observe(output, now);
            }
            else if (opcode == 3) return Task.FromResult<ProtocolHostReceipt?>(_admission.Complete(output, now));
            else if (opcode == 14 && _qr is not null && output is { Length: 146 } && output[40] == 1 && output[41] == 1)
            {
                Assert.Equal(_expectedPairingPeer, Convert.ToHexStringLower(output.AsSpan(42, 32)));
                Assert.Equal(_qr.InvitationId, output[74..90]);
                ulong operation = BinaryPrimitives.ReadUInt64LittleEndian(output.AsSpan(32));
                byte[] material = _qr.EncodeMaterial();
                return Task.FromResult<ProtocolHostReceipt?>(new(_io.Command(19, Encode(writer =>
                {
                    writer.Write(operation);
                    writer.Write((byte)1);
                    writer.Write((ushort)material.Length);
                    writer.Write(material);
                }))));
            }
            else if (opcode == 14 && _pake is not null)
            {
                bool setup = ProtocolHostPairingMaterial.Matches(output, 3, 1);
                var request = ProtocolHostPairingMaterial.Read(_io, output, 3, setup ? (byte)1 : (byte)2);
                Assert.Equal(_expectedPairingPeer, request.Peer.Value);
                if (!setup) Assert.Equal(Candidate.NativeStatus.Ok, _native.PreparePake(request.Operation, _pake.Password));
                return Task.FromResult<ProtocolHostReceipt?>(new(ProtocolHostPairingMaterial.Reply(
                    _io, request.Operation, 3, setup ? _pake.ProverSetup() : [1])));
            }
            else if (opcode is 5 or 6 or 8 or 12)
                return Task.FromResult(HandleChannelOutput(opcode, output));
            else throw new InvalidDataException($"Unexpected candidate output {opcode}");
            return Task.FromResult<ProtocolHostReceipt?>(null);
        }

        internal async Task StartAsync(ulong now, ITransportConnection? wire = null) => Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(
            _io.AddPath(_instance, wire?.Id.Value ?? Guid.NewGuid(), wire?.Descriptor ?? new(TransportProviderId.Parse("community.test"), TransportDeliveryMode.Message, 1200),
                [1], _instance, 1), now, 1)).Status);

        internal async Task<Candidate.IncomingOfferHint> InspectPendingOfferAsync(ulong now)
        {
            _now = now;
            Assert.False(await _driver.DrainAsync(32, default));
            return Candidate.ProtocolSession.InspectIncomingOffer(_outbound.Peek());
        }

        internal async Task TurnAsync(AdmissionPeer other, ulong now) => await TurnAsync(other._outbound, now);

        internal void MoveOutboundTo(Queue<byte[]> destination)
        {
            while (_outbound.TryDequeue(out var record)) destination.Enqueue(record);
        }

        internal async Task TurnAsync(Queue<byte[]> incoming, ulong now)
        {
            _now = now;
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, now, 1)).Status);
            while (incoming.TryPeek(out var record))
            {
                var result = await _native.DriveAsync((_recoveryIo ?? _io).Receive(record), now, 1);
                if (result.Status == Candidate.NativeStatus.Backpressure) break;
                Assert.Equal(Candidate.NativeStatus.Ok, result.Status);
                incoming.Dequeue();
            }
            Assert.False(await _driver.DrainAsync(32, default));
        }

        internal async Task ConfirmAsync(ulong now)
        {
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(_confirmation.Respond(Consent!, true, now), now, 1)).Status);
            _consented = true;
        }

        internal async Task PublishCapabilityAsync(ulong now)
        {
            var catalog = Encode(writer =>
            {
                writer.Write((ushort)1);
                writer.Write((ushort)17);
                writer.Write("community.example"u8);
                writer.Write((ushort)1);
                writer.Write("1"u8);
                writer.Write((byte)3);
                writer.Write((byte)7);
                writer.Write(512u);
            });
            var command = _io.Command(18, Encode(writer =>
            {
                writer.Write(1UL);
                writer.Write((ushort)catalog.Length);
                writer.Write(catalog);
            }));
            _now = now;
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(command, now, 1)).Status);
            Assert.False(await _driver.DrainAsync(32, default));
        }

        internal async Task DrainRevocationAsync(ulong now)
        {
            _now = now;
            Assert.False(await _driver.DrainAsync(32, default));
            Assert.Equal(1, _releases);
        }

        internal async Task LosePathAsync(ulong now)
        {
            _now = now;
            var revoke = Encode(writer => { writer.Write(_primaryPath!); writer.Write((ushort)0); });
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(_io.Command(3, revoke), now, 1)).Status);
            Assert.False(await _driver.DrainAsync(32, default));
            Assert.Equal(ProtocolSessionPhase.Recovering, State.Phase);
            Assert.Equal(checked((int)_activeAlias), _releases);
        }

        internal async Task BeginRecoveryAsync(AdmissionPeer remote, ulong now)
        {
            _now = now;
            var logical = SessionId.Parse(Convert.ToHexStringLower(Enumerable.Repeat((byte)9, 16).ToArray()));
            if (_temporary is null)
            {
                _temporary = new(remote.Peer, logical, () => checked((long)_now));
                State.BindTemporaryLifetime(() => _temporary.IsActive, () => (ulong?)_temporary.DeadlineUs);
            }
            uint alias = _activeAlias + 1;
            byte[] cycle = Enumerable.Repeat(checked((byte)(65 + alias)), 16).ToArray();
            var request = State.PrepareFreshRecovery(_io, cycle, now, [], (generation, completedAt) =>
                Assert.True(_temporary.RecordVerifiedReconnect(remote.Peer, logical, checked((long)generation), checked((long)completedAt))));
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(request.Command, now, 1)).Status);
            request.Accepted?.Invoke();
            _activeAlias = alias;
            _recoveryIo = new(_instance, alias, alias, (bytes, _) =>
            {
                _outbound.Enqueue(bytes.ToArray());
                return Task.FromResult(new TransportSendReceipt(bytes.Length));
            }, _ => { _releases++; return Task.CompletedTask; });
            var usage = Enumerable.Repeat(checked((byte)(_id + 10 + alias)), 16).ToArray();
            var path = _recoveryIo.AddPath(usage, Guid.NewGuid(),
                new(TransportProviderId.Parse("community.test"), TransportDeliveryMode.Message, 1200), [2], usage, 1);
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(path, now, 1)).Status);
        }

        internal async Task ExpireAsync(ulong now)
        {
            _now = now - 1;
            var before = await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, _now, 1);
            Assert.Equal(6U, before.Phase);
            Assert.Equal(now, before.NextDeadlineUs);
            _now = now;
            Assert.False(_temporary!.IsActive);
            Assert.Equal(ProtocolSessionPhase.Revoked, State.Phase);
            Assert.Null(State.VerifiedPeer);
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, now, 1)).Status);
            Assert.False(await _driver.DrainAsync(32, default));
            Assert.Equal(checked((int)_activeAlias), _releases);
        }

        internal async Task StopAsync(ulong now)
        {
            _now = now;
            await _driver.RequestStopAsync(() =>
            {
                var request = _native.Stop(now);
                Assert.True(request.Status is Candidate.NativeStatus.Ok or Candidate.NativeStatus.Busy);
            }, default);
            Assert.False(await _driver.DrainAsync(32, default));
            Assert.Equal(Candidate.NativeStatus.Ok, (await _native.DriveAsync(ReadOnlyMemory<byte>.Empty, now, 1)).Status);
            Assert.False(await _driver.DrainAsync(32, default));
            Assert.Equal(ProtocolSessionPhase.Closed, State.Phase);
            Assert.Equal(checked((int)_activeAlias), _releases);
            await _driver.DisposeAsync();
            await _native.DisposeAsync();
        }

        internal static byte[] Encode(Action<BinaryWriter> write)
        {
            using var buffer = new MemoryStream();
            using var writer = new BinaryWriter(buffer);
            write(writer);
            return buffer.ToArray();
        }

    }
}
