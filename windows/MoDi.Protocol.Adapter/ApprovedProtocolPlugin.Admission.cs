#if MODI_PROTOCOL_INTEGRATION
using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

public sealed partial class ApprovedProtocolPlugin
{
    private readonly HashSet<ProtocolIntegrationSession> _sessions = [];
    private readonly CancellationTokenSource _admissionLifetime = new();
    private Task? _sessionCleanup;

    private async Task<IProtocolAdmissionLease> AdmitIntegrationAsync(ProtocolAdmissionBinding binding,
        IProtocolAdmissionUsage usage, CancellationToken token)
    {
        PluginInstanceId owner;
        CancellationToken lifetime;
        lock (_gate)
        {
            if (!_active || _admissionAuthority is null || _monotonicClock is null ||
                !_artifact.SupportedFeatures.Any(feature => feature.CapabilityId.Value == "protocol.native-abi1"))
                throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
            owner = _instance;
            lifetime = _admissionLifetime.Token;
        }
        if (usage.Binding != binding || !usage.IsActive || binding.LocalPeer != _localPeer ||
            binding.ConnectionId.Value == Guid.Empty || binding.AttemptGeneration.Value <= 0 ||
            binding.ExpectedPeer == binding.LocalPeer)
            throw new ArgumentException("Admission attempt does not own the active physical usage");

        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime);
        attempt.CancelAfter(TimeSpan.FromSeconds(30));
        var reader = new ProtocolRecordReader(usage.Descriptor.DeliveryMode, Math.Min(65_575, usage.Descriptor.MaximumSendBytes),
            (bytes, stream) =>
            {
                var hint = ProtocolSession.InspectRecord(bytes.Span, stream);
                return new(hint.Status switch
                {
                    NativeStatus.Ok => ProtocolRecordStatus.Complete,
                    NativeStatus.WouldBlock => ProtocolRecordStatus.NeedMore,
                    _ => ProtocolRecordStatus.Invalid,
                }, checked((int)hint.Bytes));
            });
        await using var cursor = new ProtocolIntegrationSession.RecordCursor(reader, usage.ReceiveAsync, attempt.Token, provisional: true);
        byte[]? firstOffer = null;
        byte entry;
        byte[] logicalSession, pin, expected, sessionGrant;
        ulong grantVersion;
        string? registration = null;
        string? presentation = null;
        long expiresAt = 0;
        ProtocolConfirmedAdmission? recovery = null;
        var issuer = _invitationIssuer!;
        if (binding.Incoming)
        {
            firstOffer = await cursor.TakeAsync().ConfigureAwait(false);
            var offer = ProtocolSession.InspectIncomingOffer(firstOffer);
            if (offer.Status != NativeStatus.Ok || offer.Mode != 1)
                throw new InvalidDataException("A live local QR invitation or confirmed authorization is required");
            if (offer.Entry == 1)
            {
                entry = 1;
                logicalSession = offer.LogicalSession.ToArray();
                pin = offer.Invitation.ToArray();
                registration = Convert.ToHexStringLower(pin);
                if (issuer.BorrowMaterial(registration) is not { } live)
                    throw new InvalidDataException("Invitation is no longer available");
                CryptographicOperations.ZeroMemory(live);
                expected = binding.ExpectedPeer is { } peer ? Convert.FromHexString(peer.Value) : [];
                sessionGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
                grantVersion = 1;
            }
            else if (offer.Entry == 4)
            {
                if (offer.Invitation.Span.IndexOfAnyExcept((byte)0) >= 0)
                    throw new InvalidDataException("Authorized recovery cannot carry an invitation");
                logicalSession = offer.LogicalSession.ToArray();
                string logicalHex = Convert.ToHexStringLower(logicalSession);
                recovery = _admissionAuthority.ResolveReconnect(binding.ExpectedPeer, logicalHex) ??
                    throw new InvalidDataException("No confirmed durable authorization for incoming recovery");
                ValidateConfirmedAdmission(recovery, binding.LocalPeer, binding.ExpectedPeer, logicalHex);
                entry = 4;
                expected = Convert.FromHexString(recovery.VerifiedPeer.Value);
                pin = Convert.FromHexString(recovery.PublicKey);
                sessionGrant = Convert.FromHexString(recovery.Authorization);
                grantVersion = checked((ulong)recovery.Revision);
            }
            else
                throw new InvalidDataException("A live local QR invitation or confirmed authorization is required");
        }
        else
        {
            presentation = (usage as IProtocolInvitationAdmissionUsage)?.GetInvitationPresentation();
            if (presentation is not null)
            {
                var wall = DateTimeOffset.UtcNow;
                var target = PreviewIntegrationInvitation(presentation, wall);
                if (target.ExpectedPeer != binding.ExpectedPeer || target.Endpoints.All(item => item.Provider != usage.Descriptor.Id))
                    throw new InvalidDataException("Invitation does not match the confirmed target");
                var preview = ProtocolSession.InspectInvitationPresentation(presentation, checked((ulong)wall.ToUnixTimeSeconds()), 600);
                if (preview.Mode != 1) throw new InvalidDataException("Unsupported invitation authorization mode");
                entry = 1;
                expiresAt = checked((long)preview.ExpiresUnixSeconds);
                logicalSession = Guid.NewGuid().ToByteArray(bigEndian: true);
                pin = new byte[48];
                preview.InvitationId.CopyTo(pin);
                preview.IdentityKey.CopyTo(pin.AsMemory(16));
                registration = Convert.ToHexStringLower(preview.InvitationId.Span);
                expected = binding.ExpectedPeer is { } peer ? Convert.FromHexString(peer.Value) : [];
                sessionGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
                grantVersion = 1;
            }
            else
            {
                if (binding.ExpectedPeer is not { } targetPeer)
                    throw new InvalidOperationException("The selected target requires a confirmed invitation");
                recovery = _admissionAuthority.ResolveReconnect(targetPeer) ??
                    throw new InvalidOperationException("The selected target has no confirmed durable authorization");
                ValidateConfirmedAdmission(recovery, binding.LocalPeer, targetPeer, null);
                entry = 4;
                logicalSession = Convert.FromHexString(recovery.LogicalSession);
                expected = Convert.FromHexString(recovery.VerifiedPeer.Value);
                pin = Convert.FromHexString(recovery.PublicKey);
                sessionGrant = Convert.FromHexString(recovery.Authorization);
                grantVersion = checked((ulong)recovery.Revision);
            }
        }

        byte[] instance = Guid.NewGuid().ToByteArray(bigEndian: true);
        byte[] localKey = _admissionAuthority.ReadPublicKey();
        byte[] local = Convert.FromHexString(binding.LocalPeer.Value);
        byte[] pathGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
        var config = ProtocolHostSessionConfiguration.Encode(binding.Incoming, entry, 1, local, expected,
            logicalSession, instance, instance, localKey, pin, sessionGrant, Guid.NewGuid().ToByteArray(bigEndian: true), grantVersion);
        var handoff = new ProtocolUsageHandoff(usage.SendAsync);
        var io = new ProtocolHostIo(instance, 1, checked((ulong)binding.AttemptGeneration.Value), handoff.SendAsync, _ => handoff.ReleaseAsync());
        var state = new ProtocolHostSessionState(instance);
        var signer = new ProtocolHostSignature(io, instance, instance, (message, cancellation) =>
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(_admissionAuthority.Sign(localKey, message));
        });
        var qr = entry == 1 ? new ProtocolHostQrPairing(io, registration!, binding.ExpectedPeer, request =>
        {
            if (binding.Incoming) return issuer.BorrowMaterial(request.RegistrationId);
            long wall = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            return wall < expiresAt ? ProtocolInvitationCarrier.BorrowScanMaterial(presentation!, wall) : null;
        }, binding.Incoming ? request => issuer.Consume(request, (use, expiry, wall) =>
            _admissionAuthority.ConsumeInvitation(new(use.RegistrationId, use.Peer, use.Attempt, use.BindingDigest, expiry), wall)) : null) : null;
        var flow = CreateAdmissionFlow(io, state, instance, binding.LocalPeer, qr, recovery);
        var native = ProtocolSession.Create(config);
        var now = _monotonicClock;
        ProtocolIntegrationSession? session = null;
        var driver = new ProtocolHostDriver(io, signer, native.TryPoll,
            (command, at) => (int)native.DriveAsync(command, at, 32).GetAwaiter().GetResult().Status, now,
            (opcode, output, at, _) =>
            {
                if (opcode == 3) return Task.FromResult<ProtocolHostReceipt?>(flow.Complete(output, at));
                if (opcode is 5 or 6 or 8 or 11 or 12)
                    return Task.FromResult(session!.ObserveChannel(opcode, output));
                if (opcode == 10)
                {
                    state.Observe(output, at);
                    return Task.FromResult(session!.ObserveChannel(opcode, output));
                }
                state.Observe(output, at);
                return Task.FromResult<ProtocolHostReceipt?>(null);
            }, beforePoll: () => state.MaintainAuthority(io, now()) ?? session?.ReleaseClosingChannelMessage(), qrPairing: qr);
        session = new ProtocolIntegrationSession(native, io, driver, state, handoff, reader, now, binding.Incoming,
            usage.Descriptor.Id.Value, UnregisterIntegrationSession);
        try
        {
            RegisterIntegrationSession(owner, session);
            var path = io.AddPath(instance, binding.ConnectionId.Value, usage.Descriptor, [1], pathGrant, 1);
            await session.AuthenticateAsync(path, firstOffer, cursor, attempt.Token).ConfigureAwait(false);
            attempt.Token.ThrowIfCancellationRequested();
            return session.CreateHandoff(usage, owner);
        }
        catch (Exception error)
        {
            var errors = new List<Exception> { error };
            try { await cursor.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { errors.Add(cleanup); }
            try { await session.CloseAsync(default).ConfigureAwait(false); }
            catch (Exception cleanup) { errors.Add(cleanup); }
            if (errors.Count > 1) throw new AggregateException(errors);
            throw;
        }
        finally { presentation = null; }
    }

    private ProtocolHostAdmissionFlow CreateAdmissionFlow(ProtocolHostIo io, ProtocolHostSessionState state,
        byte[] instance, PeerId local, ProtocolHostQrPairing? qr, ProtocolConfirmedAdmission? recovery)
    {
        var authority = _admissionAuthority!;
        return new(new(io, instance), state, request =>
        {
            if (recovery is not null)
            {
                if (qr is not null || request.Entry != 4 || request.Mode != 1 || request.Algorithm != 1 ||
                    Convert.ToHexStringLower(request.LogicalSession.Span) != recovery.LogicalSession ||
                    Convert.ToHexStringLower(request.RemotePeer.Span) != recovery.VerifiedPeer.Value ||
                    Convert.ToHexStringLower(request.PublicKey.Span) != recovery.PublicKey ||
                    authority.StageReconnect(recovery) is null)
                    return null;
                return new(Convert.FromHexString(recovery.Authorization), checked((ulong)recovery.Revision),
                    Convert.ToUInt64(recovery.Deadline, 16), Convert.FromHexString(recovery.PermissionDigest));
            }
            if (qr is null || !qr.MatchesAdmission(request)) return null;
            var remote = PeerId.Parse(Convert.ToHexStringLower(request.RemotePeer.Span));
            if (authority.Evaluate(remote) is not long revision || revision <= 0) return null;
            return new(Guid.NewGuid().ToByteArray(bigEndian: true), checked((ulong)revision), ulong.MaxValue, new byte[32]);
        }, request =>
        {
            var grant = request.Prepared!;
            if (recovery is not null)
            {
                if (qr is not null || request.Entry != 4 || request.Mode != 1 || request.Algorithm != 1 ||
                    Convert.ToHexStringLower(request.LogicalSession.Span) != recovery.LogicalSession ||
                    Convert.ToHexStringLower(request.RemotePeer.Span) != recovery.VerifiedPeer.Value ||
                    Convert.ToHexStringLower(request.PublicKey.Span) != recovery.PublicKey ||
                    Convert.ToHexStringLower(grant.Authorization) != recovery.Authorization ||
                    grant.Revision != checked((ulong)recovery.Revision) ||
                    grant.DeadlineUs != Convert.ToUInt64(recovery.Deadline, 16) ||
                    Convert.ToHexStringLower(grant.PermissionDigest) != recovery.PermissionDigest)
                    return null;
                var confirmReconnect = authority.StageReconnect(recovery);
                return confirmReconnect is null ? null : () => state.BindLongTermAuthority(confirmReconnect());
            }
            var confirm = authority.Stage(new(Convert.ToHexStringLower(instance),
                Convert.ToHexStringLower(request.LogicalSession.Span), local,
                PeerId.Parse(Convert.ToHexStringLower(request.RemotePeer.Span)), request.Algorithm,
                Convert.ToHexStringLower(request.PublicKey.Span), Convert.ToHexStringLower(request.BindingDigest.Span),
                Convert.ToHexStringLower(request.MechanismDigest.Span), Convert.ToHexStringLower(grant.Authorization),
                checked((long)grant.Revision), grant.DeadlineUs.ToString("x16"), Convert.ToHexStringLower(grant.PermissionDigest)));
            return confirm is null ? null : () => state.BindLongTermAuthority(confirm());
        });
    }

    private static void ValidateConfirmedAdmission(ProtocolConfirmedAdmission admission, PeerId localPeer,
        PeerId? expectedPeer, string? expectedLogicalSession)
    {
        if (admission.IdentityAlgorithm != 1 || admission.Revision <= 0 ||
            admission.VerifiedPeer == localPeer ||
            (expectedPeer is { } peer && admission.VerifiedPeer != peer) ||
            (expectedLogicalSession is not null && admission.LogicalSession != expectedLogicalSession) ||
            !IsLowerHex(admission.LogicalSession, 32) ||
            !IsLowerHex(admission.VerifiedPeer.Value, 64) ||
            !IsLowerHex(admission.PublicKey, 64) ||
            !IsLowerHex(admission.Authorization, 32) ||
            !IsLowerHex(admission.Deadline, 16) ||
            !IsLowerHex(admission.PermissionDigest, 64, allowZero: true))
            throw new InvalidDataException("Invalid confirmed durable admission");
    }

    private static bool IsLowerHex(string? text, int length, bool allowZero = false) =>
        text?.Length == length && text.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') &&
        (allowZero || text.Any(c => c != '0'));

    private void RegisterIntegrationSession(PluginInstanceId owner, ProtocolIntegrationSession session)
    {
        lock (_gate)
        {
            if (!_active || _instance != owner || _sessions.Count >= 128)
                throw new InvalidOperationException("Native Session capacity unavailable");
            _sessions.Add(session);
        }
    }

    private void UnregisterIntegrationSession(ProtocolIntegrationSession session)
    {
        lock (_gate) _sessions.Remove(session);
    }

    private async Task CloseIntegrationSessionsAsync(ProtocolIntegrationSession[] sessions)
    {
        await _admissionLifetime.CancelAsync().ConfigureAwait(false);
        await Task.WhenAll(sessions.Select(session => session.CloseAsync(default))).ConfigureAwait(false);
    }
}
#endif
