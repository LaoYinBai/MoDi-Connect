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
            var invitationScope = new global::MoDi.Runtime.OwnedResourceScope();
            await using var invitation = invitationScope.CreateChild();
            var material = new CandidateQrMaterial(a.GetSnapshot().LocalPeer, b.GetSnapshot().LocalPeer,
                rightIdentity.ReadPublicKey, invitation.Resources);
            var preview = Candidate.ProtocolSession.InspectInvitationPresentation(
                material.EncodePresentation(), CandidateQrMaterial.Now, 100);
            Assert.Equal(b.GetSnapshot().LocalPeer, Convert.ToHexStringLower(preview.TargetPeer.Span));
            Assert.Equal(rightIdentity.ReadPublicKey(), preview.IdentityKey.ToArray());
            Assert.Equal(material.InvitationId, preview.InvitationId.ToArray());
            Assert.Equal((ulong)CandidateQrMaterial.Expires, preview.ExpiresUnixSeconds);
            await DriveAdmissionAsync(a, b, leftIdentity, rightIdentity, qr: material);
            Assert.Null(material.Issuer.BorrowMaterial(Convert.ToHexStringLower(material.InvitationId)));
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

    [Fact]
    public async Task Candidate_authorized_recovery_reconnects_reopened_durable_identities_opens_channel_and_rejects_revocation()
    {
        Assert.True(Verified.Value);
        DirectoryInfo root = Directory.CreateTempSubdirectory("modi-candidate-authorized-recovery-");
        try
        {
            string left = Path.Combine(root.FullName, "left");
            string right = Path.Combine(root.FullName, "right");
            var leftIdentity = OpenIdentity(left);
            var rightIdentity = OpenIdentity(right);

            // Step 1: Initial QR pairing (entry=1, GrantRevision=2) persisted to NextCoreStateStore.
            using (var a = OpenBound(left, leftIdentity))
            using (var b = OpenBound(right, rightIdentity))
            {
                var invitationScope = new global::MoDi.Runtime.OwnedResourceScope();
                await using var invitation = invitationScope.CreateChild();
                var material = new CandidateQrMaterial(a.GetSnapshot().LocalPeer, b.GetSnapshot().LocalPeer,
                    rightIdentity.ReadPublicKey, invitation.Resources);
                await DriveAdmissionAsync(a, b, leftIdentity, rightIdentity, qr: material);
                Assert.Equal(2, Assert.Single(a.GetSnapshot().Admissions!).GrantRevision);
                Assert.Equal(2, Assert.Single(b.GetSnapshot().Admissions!).GrantRevision);
            }

            // Step 2: Reopen NextCoreStateStore + ProtectedLocalIdentity -> reconnect via entry=4 WITHOUT QR + channel I/O + revocation.
            var reopenedLeftIdentity = OpenIdentity(left);
            var reopenedRightIdentity = OpenIdentity(right);
            using var reopenedLeft = OpenBound(left, reopenedLeftIdentity);
            using var reopenedRight = OpenBound(right, reopenedRightIdentity);
            var leftSaved = Assert.Single(reopenedLeft.GetSnapshot().Admissions!);
            var rightSaved = Assert.Single(reopenedRight.GetSnapshot().Admissions!);
            // Verify ProductProtocolAdmissionAuthority resolves confirmed durable admissions on both hosts.
            var leftAuthority = new global::MoDi.Desktop.Composition.ProductProtocolAdmissionAuthority(reopenedLeft, reopenedLeftIdentity);
            var rightAuthority = new global::MoDi.Desktop.Composition.ProductProtocolAdmissionAuthority(reopenedRight, reopenedRightIdentity);
            Assert.NotNull(leftAuthority.ResolveReconnect(PeerId.Parse(rightSaved.LocalPeer)));
            Assert.NotNull(rightAuthority.ResolveReconnect(null, rightSaved.LogicalSession));

            ulong now = checked((ulong)WindowsProtocolClock.NowUs());
            var initiator = new AdmissionPeer(101, 0, reopenedLeft, reopenedLeftIdentity, temporary: false, recovery: leftSaved);
            await initiator.StartAsync(now);
            var incoming = await initiator.InspectPendingOfferAsync(now);
            Assert.Equal(Candidate.NativeStatus.Ok, incoming.Status);
            Assert.Equal((byte)4, incoming.Entry);
            Assert.Equal((byte)1, incoming.Mode);
            Assert.Equal(Convert.FromHexString(rightSaved.LogicalSession), incoming.LogicalSession.ToArray());
            Assert.Equal(new byte[16], incoming.Invitation.ToArray());

            var responder = new AdmissionPeer(102, 1, reopenedRight, reopenedRightIdentity, temporary: false,
                logicalSession: incoming.LogicalSession.ToArray(), recovery: rightSaved);
            await responder.StartAsync(now);
            now++;
            async Task UntilAsync(Func<bool> condition)
            {
                for (int turn = 0; turn < 64 && !condition(); turn++, now++)
                {
                    await initiator.TurnAsync(responder, now);
                    await responder.TurnAsync(initiator, now);
                }
                Assert.True(condition());
            }

            await UntilAsync(() => initiator.State.VerifiedPeer is not null && responder.State.VerifiedPeer is not null);
            Assert.Null(initiator.Consent);
            Assert.Null(responder.Consent);
            Assert.Equal(responder.Peer, initiator.State.VerifiedPeer);
            Assert.Equal(initiator.Peer, responder.State.VerifiedPeer);
            Assert.Equal(ProtocolAuthorizationMode.LongTerm, initiator.State.AuthorizationMode);
            Assert.Single(reopenedLeft.GetSnapshot().Admissions!);
            Assert.Single(reopenedRight.GetSnapshot().Admissions!);

            // Publish capabilities, open business channel, and verify payload over the entry=4 session.
            byte[] payload = "authorized-recovery-audio-frame"u8.ToArray();
            await initiator.PublishCapabilityAsync(++now);
            await responder.PublishCapabilityAsync(now);
            await UntilAsync(() => initiator.State.PeerCapabilities.Count == 1 && responder.State.PeerCapabilities.Count == 1);
            await initiator.OpenBusinessChannelAsync(++now);
            await UntilAsync(() => initiator.ChannelAlias > 0 && responder.ChannelAlias == initiator.ChannelAlias);
            await initiator.SendBusinessMessageAsync(payload, ++now);
            await UntilAsync(() => responder.Delivery is not null);
            Assert.Equal(payload, responder.Delivery!.Message.Payload.ToArray());
            await initiator.CloseBusinessChannelAsync(++now);
            await UntilAsync(() => initiator.ChannelClosing && responder.ChannelClosing);
            await responder.ReleaseDeliveredMessageAsync(++now);
            await UntilAsync(() => initiator.ChannelClosed && responder.ChannelClosed);

            // Live revocation withdraws authority on the entry=4 session and blocks future reconnect.
            reopenedRight.Revoke(initiator.Peer);
            Assert.Equal(ProtocolSessionPhase.Revoked, responder.State.Phase);
            await responder.DrainRevocationAsync(++now);
            await initiator.StopAsync(++now);
            await responder.StopAsync(now);

            var rightAuthorityAfterRevoke = new global::MoDi.Desktop.Composition.ProductProtocolAdmissionAuthority(reopenedRight, reopenedRightIdentity);
            Assert.Null(rightAuthorityAfterRevoke.Evaluate(initiator.Peer));
            Assert.Null(rightAuthorityAfterRevoke.ResolveReconnect(initiator.Peer));
            Assert.Null(rightAuthorityAfterRevoke.ResolveReconnect(null, rightSaved.LogicalSession));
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
        var b = new AdmissionPeer(82, 1, right, rightIdentity, temporary, qr: qr, pake: pake, logicalSession: incoming.LogicalSession.ToArray());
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

    [Fact]
    public async Task Issued_invitation_is_removed_by_durable_use_expiry_or_scope_close()
    {
        byte[] publicKey = Candidate.HostIdentityCrypto.PublicKey(new byte[32]);
        var peer = PeerId.Parse(Convert.ToHexStringLower(Candidate.HostIdentityCrypto.InitialPeerId(publicKey)));
        var now = DateTimeOffset.FromUnixTimeSeconds(1900);
        var issuer = new ProtocolInvitationIssuer(peer, () => publicKey, () => now);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var scope = new global::MoDi.Runtime.OwnedResourceScope();
        var endpoint = new ProtocolInvitationEndpoint(TransportProviderId.Parse("community.test"), TransportEndpoint.Parse("fixture:qr"));
        string Issue()
        {
            var issued = issuer.Issue([endpoint], now.AddSeconds(15), scope);
            var preview = Candidate.ProtocolSession.InspectInvitationPresentation(issued.Presentation,
                checked((ulong)now.ToUnixTimeSeconds()), 600);
            Assert.Equal(peer.Value, Convert.ToHexStringLower(preview.TargetPeer.Span));
            return Convert.ToHexStringLower(preview.InvitationId.Span);
        }

        string id = Issue();
        var request = new ProtocolHostPairingRequest(1, PeerId.Parse("fixture.peer"), id, "attempt", "binding", 10);
        Assert.NotNull(issuer.BorrowMaterial(id));
        Assert.False(issuer.Consume(request, (_, _, _) => false));
        Assert.NotNull(issuer.BorrowMaterial(id));
        Assert.True(issuer.Consume(request, (_, expiry, acceptedAt) => expiry == 1915 && acceptedAt == 1900));
        Assert.Null(issuer.BorrowMaterial(id));
        Assert.False(issuer.Consume(request, (_, _, _) => throw new InvalidOperationException()));

        string expired = Issue();
        now = now.AddSeconds(15);
        Assert.Null(issuer.BorrowMaterial(expired));
        string revoked = Issue();
        await scope.StopAsync(deadline.Token);
        Assert.Null(issuer.BorrowMaterial(revoked));
    }

    private sealed class CandidateQrMaterial
    {
        internal const long Now = 1_900, Expires = 2_000;
        internal ProtocolInvitationIssuer Issuer { get; }
        internal byte[] InvitationId { get; }
        private readonly string _initiator, _responder, _presentation;

        internal CandidateQrMaterial(string initiator, string responder, Func<byte[]> readPublicKey, IResourceScope scope)
        {
            _initiator = initiator;
            _responder = responder;
            Issuer = new ProtocolInvitationIssuer(PeerId.Parse(responder), readPublicKey, () => DateTimeOffset.FromUnixTimeSeconds(Now));
            var issued = Issuer.Issue(
                [new(TransportProviderId.Parse("community.test"), TransportEndpoint.Parse("fixture:qr"))],
                DateTimeOffset.FromUnixTimeSeconds(Expires), scope);
            _presentation = issued.Presentation;
            InvitationId = Candidate.ProtocolSession.InspectInvitationPresentation(_presentation, (ulong)Now, 100)
                .InvitationId.ToArray();
        }

        internal string ExpectedPeer(byte role) => role == 0 ? _responder : _initiator;
        internal string EncodePresentation() => _presentation;

        internal byte[] EncodeMaterial(byte role)
        {
            if (role == 1)
                return Issuer.BorrowMaterial(Convert.ToHexStringLower(InvitationId)) ?? throw new InvalidOperationException("Invitation is unavailable");
            string base64 = _presentation[ProtocolInvitationCarrier.Prefix.Length..].Replace('-', '+').Replace('_', '/');
            byte[] carrier = Convert.FromBase64String(base64.PadRight((base64.Length + 3) / 4 * 4, '='));
            try
            {
                byte[] material = new byte[sizeof(long) + carrier.Length];
                BinaryPrimitives.WriteInt64LittleEndian(material, Now);
                carrier.CopyTo(material, sizeof(long));
                return material;
            }
            finally { CryptographicOperations.ZeroMemory(carrier); }
        }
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
        private readonly byte[] _logicalSession;
        private readonly byte _id;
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
            ProtocolUsageHandoff? physicalUsage = null, byte[]? logicalSession = null, StoredAdmission? recovery = null)
        {
            _id = id;
            _role = role;
            _logicalSession = role == 0
                ? (recovery is not null ? Convert.FromHexString(recovery.LogicalSession) : Guid.NewGuid().ToByteArray(bigEndian: true))
                : logicalSession ?? throw new ArgumentNullException(nameof(logicalSession));
            Assert.Equal(16, _logicalSession.Length);
            _pake = role == 0 ? pake : null;
            _expectedPairingPeer = recovery?.RemotePeer ?? qr?.ExpectedPeer(role) ?? pake?.ExpectedPeer(role);
            _entry = recovery is not null ? (byte)4 : qr is not null ? (byte)1 : pake is not null ? (byte)3 : (byte)2;
            byte[]? registration = recovery is not null ? Convert.FromHexString(recovery.PublicKey) : qr?.InvitationId ?? pake?.Registration;
            byte[] sessionGrant = recovery is not null ? Convert.FromHexString(recovery.Authorization) : Enumerable.Repeat(id, 16).ToArray();
            _instance = Enumerable.Repeat(id, 16).ToArray();
            byte[] publicKey = identity.ReadPublicKey();
            Assert.Equal(32, publicKey.Length);
            byte[] peer = Candidate.HostIdentityCrypto.InitialPeerId(publicKey);
            Peer = PeerId.Parse(Convert.ToHexStringLower(peer));
            Assert.Equal(store.GetSnapshot().LocalPeer, Peer.Value);
            _native = Candidate.ProtocolSession.Create(ProtocolHostSessionConfiguration.Encode(
                role == 1, _entry, temporary ? (byte)2 : (byte)1, peer,
                _expectedPairingPeer is null ? [] : Convert.FromHexString(_expectedPairingPeer),
                _logicalSession, _instance, [id], publicKey, registration ?? [], sessionGrant, _instance,
                recovery is not null ? checked((ulong)recovery.GrantRevision) : 1UL));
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
            var qrPairing = qr is null ? null : new ProtocolHostQrPairing(_io,
                Convert.ToHexStringLower(qr.InvitationId), PeerId.Parse(qr.ExpectedPeer(role)),
                _ => qr.EncodeMaterial(role),
                role == 1 ? request => qr.Issuer.Consume(request, (use, expiry, now) =>
                    store.TryConsumeQrInvitation(new(use.RegistrationId, use.Peer.Value,
                        use.Attempt, use.BindingDigest, 1, expiry), now)) : null);
            _admission = new(new(_io, _instance), State, request =>
                recovery is not null && request.Entry == 4 && request.Mode == 1
                    ? new(Convert.FromHexString(recovery.Authorization), checked((ulong)recovery.GrantRevision),
                        Convert.ToUInt64(recovery.GrantDeadline, 16), Convert.FromHexString(recovery.PermissionDigest))
                    : (request.Entry == 2 && _consented && Consent?.Peer.Value == Convert.ToHexStringLower(request.RemotePeer.Span) ||
                        qrPairing?.MatchesAdmission(request) == true ||
                        _entry == 3 && request.Entry == 3 && _expectedPairingPeer == Convert.ToHexStringLower(request.RemotePeer.Span))
                        ? new(_instance, 2, ulong.MaxValue, new byte[32])
                        : null,
                request =>
                {
                    if (recovery is not null && request.Entry == 4)
                    {
                        return () => State.BindLongTermAuthority(() =>
                            store.GetSnapshot().Admissions?.Any(a => a.Confirmed && a.Authorization == recovery.Authorization) == true);
                    }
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
            var pakeVerifier = pake is null || role != 1 ? null : new ProtocolHostPakeVerifier(_io, pake.Parameters,
                (request, digest, use) => request.Peer.Value == _expectedPairingPeer &&
                    store.WithPakeVerifierRecord(request.RegistrationId, digest, pake.Window, request.Attempt,
                        CandidatePakeMaterial.Now, WindowsIdentityProtection.Unprotect, use));
            var signer = new ProtocolHostSignature(_io, _instance, [id], (bytes, _) => Task.FromResult(identity.Sign(publicKey, bytes)));
            _driver = new(_io, signer, _native.TryPoll, (bytes, now) => (int)_native.DriveAsync(bytes, now, 1).Result.Status,
                () => _now, CompleteHostAsync, (alias, generation) => alias == _activeAlias && generation == alias ? _recoveryIo : null,
                () => State.MaintainAuthority(_io, _now), qrPairing, pakeVerifier);
        }

        private Task<ProtocolHostReceipt?> CompleteHostAsync(ushort opcode, byte[] output, ulong now, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (opcode == 4) Consent = _confirmation.Read(output);
            else if (opcode is 7 or 10 or 16 or 17 or 18)
            {
                if (opcode == 16 && BinaryPrimitives.ReadUInt32LittleEndian(output.AsSpan(32)) == _activeAlias && output[76] == 4)
                    _primaryPath = output[32..52];
                State.Observe(output, now);
            }
            else if (opcode == 3) return Task.FromResult<ProtocolHostReceipt?>(_admission.Complete(output, now));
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

        internal async Task<Candidate.IncomingOfferHint> InspectPendingOfferAsync(ulong now, Queue<byte[]>? physicalOutput = null)
        {
            _now = now;
            Assert.False(await _driver.DrainAsync(32, default));
            return Candidate.ProtocolSession.InspectIncomingOffer((physicalOutput ?? _outbound).Peek());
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
            var logical = SessionId.Parse(Convert.ToHexStringLower(_logicalSession));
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
