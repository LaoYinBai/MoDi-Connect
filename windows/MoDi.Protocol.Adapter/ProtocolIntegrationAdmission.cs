#if MODI_PROTOCOL_INTEGRATION
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;
using MoDi.Protocol;

namespace MoDi.Protocol.Adapter;

internal static class ProtocolIntegrationAdmission
{
    internal static ProtocolInvitationTarget PreviewInvitation(string presentation, DateTimeOffset now)
    {
        var preview = ProtocolSession.InspectInvitationPresentation(presentation, checked((ulong)now.ToUnixTimeSeconds()), 600);
        if (preview.IdentityAlgorithm != 1 || preview.IdentityKey.Length != 32 || preview.Mode is not (1 or 2) ||
            !HostIdentityCrypto.InitialPeerId(preview.IdentityKey.Span).AsSpan().SequenceEqual(preview.TargetPeer.Span))
            throw new FormatException("Invitation target does not match its initial identity");

        var utf8 = new UTF8Encoding(false, true);
        var endpoints = preview.Hints.Select(hint =>
        {
            var endpoint = utf8.GetString(hint.Endpoint.Span);
            if (endpoint.Any(char.IsControl)) throw new FormatException("Invalid invitation endpoint");
            return new ProtocolInvitationEndpoint(TransportProviderId.Parse(utf8.GetString(hint.Provider.Span)),
                TransportEndpoint.Parse(endpoint));
        }).ToArray();
        if (endpoints.Length == 0 || endpoints.Distinct().Count() != endpoints.Length)
            throw new FormatException("Invitation requires unique endpoints");
        return new(PeerId.Parse(Convert.ToHexStringLower(preview.TargetPeer.Span)), Array.AsReadOnly(endpoints),
            DateTimeOffset.FromUnixTimeSeconds(checked((long)preview.ExpiresUnixSeconds)),
            preview.Mode == 2 ? ProtocolAuthorizationMode.Temporary : ProtocolAuthorizationMode.LongTerm);
    }

    internal static async Task<IProtocolAdmissionLease> AdmitCoreAsync(
        PeerId localPeer,
        PluginInstanceId owner,
        IProtocolAdmissionAuthority admissionAuthority,
        ProtocolInvitationIssuer issuer,
        Func<ulong> monotonicClock,
        Func<DateTimeOffset> wallClock,
        Action<ProtocolIntegrationSession> registerSession,
        Action<ProtocolIntegrationSession> unregisterSession,
        ProtocolAdmissionBinding binding,
        IProtocolAdmissionUsage usage,
        CancellationToken lifetime,
        CancellationToken token,
        Func<IReadOnlyList<MoDi.App.Contracts.Transports.TransportProviderDescriptor>>? transportProviders = null)
    {
        if (usage.Binding != binding || !usage.IsActive || binding.LocalPeer != localPeer ||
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
        byte mode;
        ProtocolAuthorizationMode modeEnum;
        byte[] logicalSession, pin, expected, sessionGrant;
        ulong grantVersion;
        string? registration = null;
        string? presentation = null;
        long expiresAt = 0;
        ProtocolConfirmedAdmission? recovery = null;
        ProtocolPakeVerifierBinding? pakeVerifierBinding = null;
        IProtocolPakeAdmissionUsage? pakeProverUsage = null;
        byte[]? pakeProverParams = null;
        Guid? sasPromptId = null;

        if (binding.Incoming)
        {
            firstOffer = await cursor.TakeAsync().ConfigureAwait(false);
            var offer = ProtocolSession.InspectIncomingOffer(firstOffer);
            if (offer.Status != NativeStatus.Ok || offer.Mode is not (1 or 2))
                throw new InvalidDataException("A live local pairing offer or confirmed authorization is required");
            mode = offer.Mode;
            modeEnum = mode == 2 ? ProtocolAuthorizationMode.Temporary : ProtocolAuthorizationMode.LongTerm;
            if (offer.Entry == 1)
            {
                entry = 1;
                logicalSession = offer.LogicalSession.ToArray();
                pin = offer.Invitation.ToArray();
                registration = Convert.ToHexStringLower(pin);
                if (issuer.BorrowMaterial(registration, mode) is not { } live)
                    throw new InvalidDataException("Invitation is no longer available or mode does not match");
                CryptographicOperations.ZeroMemory(live);
                expected = binding.ExpectedPeer is { } peer ? Convert.FromHexString(peer.Value) : [];
                sessionGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
                grantVersion = 1;
            }
            else if (offer.Entry == 2)
            {
                if (offer.Invitation.Span.IndexOfAnyExcept((byte)0) >= 0)
                    throw new InvalidDataException("SAS offer cannot carry an invitation identifier");
                entry = 2;
                logicalSession = offer.LogicalSession.ToArray();
                pin = [];
                expected = binding.ExpectedPeer is { } peer ? Convert.FromHexString(peer.Value) : [];
                sessionGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
                grantVersion = 1;
            }
            else if (offer.Entry == 3)
            {
                pin = offer.Invitation.ToArray();
                if (pin.Length != 16 || pin.AsSpan().IndexOfAnyExcept((byte)0) < 0)
                    throw new InvalidDataException("PAKE offer requires a valid registration identifier");
                registration = Convert.ToHexStringLower(pin);
                pakeVerifierBinding = admissionAuthority.ResolvePakeVerifier(registration, modeEnum) ??
                    throw new InvalidDataException("No active PAKE verification window matches the incoming registration and mode");
                if (pakeVerifierBinding.AllowedMode != modeEnum)
                    throw new InvalidDataException("PAKE authorization mode mismatch");
                entry = 3;
                logicalSession = offer.LogicalSession.ToArray();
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
                recovery = admissionAuthority.ResolveReconnect(binding.ExpectedPeer, logicalHex, modeEnum) ??
                    throw new InvalidDataException("No confirmed authorization for incoming recovery");
                if (recovery.Mode != modeEnum)
                    throw new InvalidDataException("Authorized recovery mode mismatch");
                ValidateConfirmedAdmission(recovery, binding.LocalPeer, binding.ExpectedPeer, logicalHex);
                entry = 4;
                expected = Convert.FromHexString(recovery.VerifiedPeer.Value);
                pin = Convert.FromHexString(recovery.PublicKey);
                sessionGrant = Convert.FromHexString(recovery.Authorization);
                grantVersion = checked((ulong)recovery.Revision);
            }
            else
            {
                throw new InvalidDataException("A live local QR invitation or confirmed authorization is required");
            }
        }
        else
        {
            presentation = (usage as IProtocolInvitationAdmissionUsage)?.GetInvitationPresentation();
            var sasMode = (usage as IProtocolSasAdmissionUsage)?.GetSasAuthorizationMode();
            var pakeMode = (usage as IProtocolPakeAdmissionUsage)?.GetPakeAuthorizationMode();
            if (presentation is not null)
            {
                var wall = wallClock();
                var target = PreviewInvitation(presentation, wall);
                if (target.ExpectedPeer != binding.ExpectedPeer || target.Endpoints.All(item => item.Provider != usage.Descriptor.Id))
                    throw new InvalidDataException("Invitation does not match the confirmed target");
                var preview = ProtocolSession.InspectInvitationPresentation(presentation, checked((ulong)wall.ToUnixTimeSeconds()), 600);
                if (preview.Mode is not (1 or 2)) throw new InvalidDataException("Unsupported invitation authorization mode");
                entry = 1;
                mode = preview.Mode;
                modeEnum = mode == 2 ? ProtocolAuthorizationMode.Temporary : ProtocolAuthorizationMode.LongTerm;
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
            else if (sasMode is { } explicitSasMode)
            {
                entry = 2;
                modeEnum = explicitSasMode;
                mode = explicitSasMode == ProtocolAuthorizationMode.Temporary ? (byte)2 : (byte)1;
                logicalSession = Guid.NewGuid().ToByteArray(bigEndian: true);
                pin = [];
                expected = binding.ExpectedPeer is { } peer ? Convert.FromHexString(peer.Value) : [];
                sessionGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
                grantVersion = 1;
            }
            else if (pakeMode is { } explicitPakeMode && usage is IProtocolPakeAdmissionUsage pakeUsage)
            {
                var rawParams = pakeUsage.GetPakeParameters();
                if (rawParams.Length is < 46 or > 301 || rawParams.Span[..16].IndexOfAnyExcept((byte)0) < 0)
                    throw new ArgumentException("Invalid PAKE prover parameters");
                pakeProverUsage = pakeUsage;
                pakeProverParams = rawParams.ToArray();
                entry = 3;
                modeEnum = explicitPakeMode;
                mode = explicitPakeMode == ProtocolAuthorizationMode.Temporary ? (byte)2 : (byte)1;
                logicalSession = Guid.NewGuid().ToByteArray(bigEndian: true);
                pin = pakeProverParams[..16];
                registration = Convert.ToHexStringLower(pin);
                expected = binding.ExpectedPeer is { } peer ? Convert.FromHexString(peer.Value) : [];
                sessionGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
                grantVersion = 1;
            }
            else
            {
                if (binding.ExpectedPeer is not { } targetPeer)
                    throw new InvalidOperationException("The selected target requires a confirmed invitation");
                recovery = admissionAuthority.ResolveReconnect(targetPeer, null, null) ??
                    throw new InvalidOperationException("The selected target has no confirmed durable authorization");
                ValidateConfirmedAdmission(recovery, binding.LocalPeer, targetPeer, null);
                entry = 4;
                modeEnum = recovery.Mode;
                mode = modeEnum == ProtocolAuthorizationMode.Temporary ? (byte)2 : (byte)1;
                logicalSession = Convert.FromHexString(recovery.LogicalSession);
                expected = Convert.FromHexString(recovery.VerifiedPeer.Value);
                pin = Convert.FromHexString(recovery.PublicKey);
                sessionGrant = Convert.FromHexString(recovery.Authorization);
                grantVersion = checked((ulong)recovery.Revision);
            }
        }

        byte[] instance = Guid.NewGuid().ToByteArray(bigEndian: true);
        byte[] localKey = admissionAuthority.ReadPublicKey();
        byte[] local = Convert.FromHexString(binding.LocalPeer.Value);
        byte[] pathGrant = Guid.NewGuid().ToByteArray(bigEndian: true);
        ulong ioGeneration = checked((ulong)binding.AttemptGeneration.Value);
        var config = ProtocolHostSessionConfiguration.Encode(binding.Incoming, entry, mode, local, expected,
            logicalSession, instance, instance, localKey, pin, sessionGrant, Guid.NewGuid().ToByteArray(bigEndian: true), grantVersion);
        var handoff = new ProtocolUsageHandoff(usage.SendAsync);
        var io = new ProtocolHostIo(instance, 1, ioGeneration, handoff.SendAsync, _ => handoff.ReleaseAsync());
        var state = new ProtocolHostSessionState(instance);
        var signer = new ProtocolHostSignature(io, instance, instance, (message, cancellation) =>
        {
            cancellation.ThrowIfCancellationRequested();
            return Task.FromResult(admissionAuthority.Sign(localKey, message));
        });
        var qr = entry == 1 ? new ProtocolHostQrPairing(io, registration!, binding.ExpectedPeer, request =>
        {
            if (binding.Incoming) return issuer.BorrowMaterial(request.RegistrationId, mode);
            long wall = wallClock().ToUnixTimeSeconds();
            return wall < expiresAt ? ProtocolInvitationCarrier.BorrowScanMaterial(presentation!, wall) : null;
        }, binding.Incoming ? request => issuer.Consume(request, (use, expiry, wall) =>
            admissionAuthority.ConsumeInvitation(new(use.RegistrationId, use.Peer, use.Attempt, use.BindingDigest, expiry, modeEnum), wall)) : null,
            expectedMode: mode) : null;

        var pakeVerifier = entry == 3 && binding.Incoming && pakeVerifierBinding is not null
            ? new ProtocolHostPakeVerifier(io, pakeVerifierBinding.Parameters.Span, (request, digest, use) =>
                (binding.ExpectedPeer is null || request.Peer == binding.ExpectedPeer.Value) &&
                pakeVerifierBinding.TryBorrowVerifier(
                    new ProtocolPakeUse(request.Peer, request.RegistrationId, request.Attempt, request.BindingDigest),
                    digest,
                    use))
            : null;

        var confirmation = entry == 2 ? new ProtocolHostConfirmation(io) : null;
        ProtocolHostConfirmation.Request? sasRequest = null;
        int sasResponded = 0;
        int sasLocallyAccepted = 0;

        var now = monotonicClock;
        var flow = CreateAdmissionFlow(admissionAuthority, io, state, instance, binding.LocalPeer, entry, mode, modeEnum, qr, recovery,
            () => Volatile.Read(ref sasLocallyAccepted) != 0 ? sasRequest?.Peer : null, now);
        var native = ProtocolSession.Create(config);
        ProtocolIntegrationSession? session = null;
        var driver = new ProtocolHostDriver(io, signer, native.TryPoll,
            (command, at) => (int)native.DriveAsync(command, at, 32).GetAwaiter().GetResult().Status, now,
            (opcode, output, at, _) =>
            {
                if (opcode == 3) return Task.FromResult<ProtocolHostReceipt?>(flow.Complete(output, at));
                if (opcode == 4)
                {
                    if (confirmation is null || sasRequest is not null)
                        throw new InvalidDataException("Unexpected native SAS confirmation request");
                    var req = confirmation.Read(output);
                    if ((binding.ExpectedPeer is { } expectedTarget && req.Peer != expectedTarget) ||
                        admissionAuthority.Evaluate(req.Peer, entry, modeEnum) is null)
                    {
                        return Task.FromResult<ProtocolHostReceipt?>(new(confirmation.Respond(req, false, at)));
                    }
                    sasRequest = req;
                    var promptId = Guid.NewGuid();
                    sasPromptId = promptId;
                    admissionAuthority.RegisterSasPrompt(new ProtocolSasConfirmationProposal(
                        promptId,
                        req.Peer,
                        req.Digits,
                        modeEnum,
                        binding.Incoming,
                        async (accepted, callerToken) =>
                        {
                            if (Interlocked.CompareExchange(ref sasResponded, 1, 0) != 0) return false;
                            admissionAuthority.RemoveSasPrompt(promptId);
                            if (!accepted)
                            {
                                try
                                {
                                    await session!.SubmitControlAsync(() => confirmation.Respond(req, false, now()), CancellationToken.None).ConfigureAwait(false);
                                }
                                catch { }
                                await attempt.CancelAsync().ConfigureAwait(false);
                                return true;
                            }
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(callerToken, attempt.Token);
                            Volatile.Write(ref sasLocallyAccepted, 1);
                            await session!.SubmitControlAsync(() => confirmation.Respond(req, true, now()), linked.Token).ConfigureAwait(false);
                            return true;
                        }));
                    return Task.FromResult<ProtocolHostReceipt?>(null);
                }
                if (opcode == 14 && entry == 3 && !binding.Incoming && pakeProverUsage is not null && pakeProverParams is not null)
                {
                    bool isSetup = ProtocolHostPairingMaterial.Matches(output, 3, 1);
                    var req = ProtocolHostPairingMaterial.Read(io, output, 3, isSetup ? (byte)1 : (byte)2);
                    if (req.RegistrationId != registration ||
                        (binding.ExpectedPeer is { } expectedTarget && req.Peer != expectedTarget))
                    {
                        return Task.FromResult<ProtocolHostReceipt?>(new(ProtocolHostPairingMaterial.Reply(io, req.Operation, 3, [])));
                    }
                    if (isSetup)
                    {
                        byte[] setupMaterial = new byte[5 + pakeProverParams.Length];
                        setupMaterial[0] = 1;
                        BinaryPrimitives.WriteUInt16LittleEndian(setupMaterial.AsSpan(1, 2), checked((ushort)pakeProverParams.Length));
                        pakeProverParams.CopyTo(setupMaterial, 3);
                        BinaryPrimitives.WriteUInt16LittleEndian(setupMaterial.AsSpan(3 + pakeProverParams.Length, 2), 0);
                        return Task.FromResult<ProtocolHostReceipt?>(
                            new(ProtocolHostPairingMaterial.Reply(io, req.Operation, 3, setupMaterial), Sensitive: true));
                    }
                    bool prepared = pakeProverUsage.UsePakeSecret(secret => native.PreparePake(req.Operation, secret) == NativeStatus.Ok);
                    return Task.FromResult<ProtocolHostReceipt?>(
                        new(ProtocolHostPairingMaterial.Reply(io, req.Operation, 3, [prepared ? (byte)1 : (byte)0])));
                }
                if (opcode is 5 or 6 or 8 or 11 or 12)
                    return Task.FromResult(session!.ObserveChannel(opcode, output));
                if (opcode == 10)
                {
                    state.Observe(output, at);
                    return Task.FromResult(session!.ObserveChannel(opcode, output));
                }
                state.Observe(output, at);
                return Task.FromResult<ProtocolHostReceipt?>(null);
            },
            resolveUsage: (alias, gen) => session?.ResolveUsage(alias, gen),
            beforePoll: () => state.MaintainAuthority(io, now()) ?? session?.ReleaseClosingChannelMessage(),
            qrPairing: qr,
            pakeVerifier: pakeVerifier);

        session = new ProtocolIntegrationSession(native, io, driver, state, handoff, reader, now, binding.Incoming,
            usage.Descriptor.Id.Value, unregisterSession, owner, instance, ioGeneration, transportProviders);
        try
        {
            registerSession(session);
            var path = io.AddPath(instance, binding.ConnectionId.Value, usage.Descriptor, [1], pathGrant, 1);
            await session.AuthenticateAsync(path, firstOffer, cursor, attempt.Token).ConfigureAwait(false);
            attempt.Token.ThrowIfCancellationRequested();
            return session.CreateHandoff(usage, owner);
        }
        catch (Exception error)
        {
            var errors = new List<Exception> { error };
            if (confirmation is not null && sasRequest is { } pendingSas &&
                Interlocked.CompareExchange(ref sasResponded, 1, 0) == 0)
            {
                try
                {
                    await session.SubmitControlAsync(() => confirmation.Respond(pendingSas, false, now()), CancellationToken.None).ConfigureAwait(false);
                }
                catch { }
            }
            try { await cursor.DisposeAsync().ConfigureAwait(false); }
            catch (Exception cleanup) { errors.Add(cleanup); }
            try { await session.CloseAsync(default).ConfigureAwait(false); }
            catch (Exception cleanup) { errors.Add(cleanup); }
            if (errors.Count > 1) throw new AggregateException(errors);
            throw;
        }
        finally
        {
            presentation = null;
            if (sasPromptId is { } activePrompt) admissionAuthority.RemoveSasPrompt(activePrompt);
        }
    }

    private static ProtocolHostAdmissionFlow CreateAdmissionFlow(
        IProtocolAdmissionAuthority authority,
        ProtocolHostIo io,
        ProtocolHostSessionState state,
        byte[] instance,
        PeerId local,
        byte expectedEntry,
        byte expectedMode,
        ProtocolAuthorizationMode expectedModeEnum,
        ProtocolHostQrPairing? qr,
        ProtocolConfirmedAdmission? recovery,
        Func<PeerId?> confirmedSasPeer,
        Func<ulong> nowUs)
    {
        return new(
            new(io, instance),
            state,
            evaluate: request =>
            {
                if (request.Entry != expectedEntry || request.Mode != expectedMode || request.Algorithm != 1)
                    return null;
                var remote = PeerId.Parse(Convert.ToHexStringLower(request.RemotePeer.Span));
                if (recovery is not null)
                {
                    if (qr is not null || request.Entry != 4 ||
                        Convert.ToHexStringLower(request.LogicalSession.Span) != recovery.LogicalSession ||
                        remote != recovery.VerifiedPeer ||
                        Convert.ToHexStringLower(request.PublicKey.Span) != recovery.PublicKey)
                        return null;
                    if (expectedModeEnum == ProtocolAuthorizationMode.LongTerm)
                    {
                        if (authority.StageReconnect(recovery) is null) return null;
                    }
                    else
                    {
                        if (authority.Evaluate(remote, 4, ProtocolAuthorizationMode.Temporary) is null) return null;
                    }
                    return new(Convert.FromHexString(recovery.Authorization), checked((ulong)recovery.Revision),
                        Convert.ToUInt64(recovery.Deadline, 16), Convert.FromHexString(recovery.PermissionDigest));
                }
                if (request.Entry == 1 && (qr is null || !qr.MatchesAdmission(request))) return null;
                if (request.Entry == 2 && confirmedSasPeer() != remote) return null;
                if (authority.Evaluate(remote, request.Entry, expectedModeEnum) is not long revision || revision <= 0)
                    return null;
                return new(Guid.NewGuid().ToByteArray(bigEndian: true), checked((ulong)revision), ulong.MaxValue, new byte[32]);
            },
            stage: request =>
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
                var confirm = authority.Stage(BuildEvidence(instance, local, request, grant), request.Entry);
                return confirm is null ? null : () => state.BindLongTermAuthority(confirm());
            },
            stageTemporary: request =>
            {
                var grant = request.Prepared!;
                if (recovery is not null)
                {
                    if (qr is not null || request.Entry != 4 || request.Mode != 2 || request.Algorithm != 1 ||
                        Convert.ToHexStringLower(request.LogicalSession.Span) != recovery.LogicalSession ||
                        Convert.ToHexStringLower(request.RemotePeer.Span) != recovery.VerifiedPeer.Value ||
                        Convert.ToHexStringLower(request.PublicKey.Span) != recovery.PublicKey ||
                        Convert.ToHexStringLower(grant.Authorization) != recovery.Authorization ||
                        grant.Revision != checked((ulong)recovery.Revision) ||
                        Convert.ToHexStringLower(grant.PermissionDigest) != recovery.PermissionDigest)
                        return null;
                    return authority.StageTemporaryReconnect(recovery, nowUs, state.BindTemporaryLifetime);
                }
                return authority.StageTemporary(BuildEvidence(instance, local, request, grant), request.Entry, state.BindTemporaryLifetime);
            });
    }

    private static ProtocolAdmissionEvidence BuildEvidence(byte[] instance, PeerId local,
        ProtocolHostAdmission.Request request, ProtocolHostGrant grant) =>
        new(
            Convert.ToHexStringLower(instance),
            Convert.ToHexStringLower(request.LogicalSession.Span),
            local,
            PeerId.Parse(Convert.ToHexStringLower(request.RemotePeer.Span)),
            request.Algorithm,
            Convert.ToHexStringLower(request.PublicKey.Span),
            Convert.ToHexStringLower(request.BindingDigest.Span),
            Convert.ToHexStringLower(request.MechanismDigest.Span),
            Convert.ToHexStringLower(grant.Authorization),
            checked((long)grant.Revision),
            grant.DeadlineUs.ToString("x16"),
            Convert.ToHexStringLower(grant.PermissionDigest));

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
}
#endif
