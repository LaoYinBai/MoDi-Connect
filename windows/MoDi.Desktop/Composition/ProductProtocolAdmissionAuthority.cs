using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Peers;
using MoDi.App.Contracts.Protocols;
using MoDi.Protocol.Adapter;
using MoDi.State;

namespace MoDi.Desktop.Composition;

internal sealed class ProductProtocolAdmissionAuthority : IProtocolAdmissionAuthority
{
    private sealed class SasPromptEntry(
        ProtocolSasConfirmationProposal proposal,
        string verificationDigits)
    {
        public ProtocolSasConfirmationProposal Proposal { get; } = proposal;
        public string VerificationDigits { get; } = verificationDigits;
        public volatile bool LocalConfirmed;
    }

    private sealed record PakeWindowEntry(
        string RegistrationId,
        string WindowId,
        ProtocolAuthorizationMode AllowedMode,
        long ExpiresUnixSeconds,
        int MaxAttempts,
        byte[] Parameters);

    private sealed class TemporaryEntry(
        string logicalSession,
        SessionId logicalSessionId,
        PeerId verifiedPeer,
        int identityAlgorithm,
        string publicKey,
        string authorization,
        long revision,
        string permissionDigest,
        TemporaryAuthorization window)
    {
        public string LogicalSession { get; } = logicalSession;
        public SessionId LogicalSessionId { get; } = logicalSessionId;
        public PeerId VerifiedPeer { get; } = verifiedPeer;
        public int IdentityAlgorithm { get; } = identityAlgorithm;
        public string PublicKey { get; } = publicKey;
        public string Authorization { get; } = authorization;
        public long Revision { get; } = revision;
        public string PermissionDigest { get; } = permissionDigest;
        public TemporaryAuthorization Window { get; } = window;
        public long ReconnectGeneration;
    }

    private readonly NextCoreStateStore _state;
    private readonly ProtectedLocalIdentity _identity;
    private readonly Func<long> _monotonicClockUs;
    private readonly Func<DateTimeOffset> _wallClock;
    private readonly Func<byte[], byte[]> _protect;
    private readonly Func<byte[], byte[]> _unprotect;
    private readonly object _gate = new();
    private readonly Dictionary<Guid, SasPromptEntry> _sasPrompts = [];
    private readonly Dictionary<string, byte[]> _pakeParameters = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PakeWindowEntry> _pakeWindows = new(StringComparer.Ordinal);
    private readonly Dictionary<PeerId, TemporaryEntry> _temporaryByPeer = [];
    private ProtocolAuthorizationMode _selectedMode = ProtocolAuthorizationMode.LongTerm;

    public ProductProtocolAdmissionAuthority(
        NextCoreStateStore state,
        ProtectedLocalIdentity identity,
        Func<long>? monotonicClockUs = null,
        Func<DateTimeOffset>? wallClock = null,
        Func<byte[], byte[]>? protect = null,
        Func<byte[], byte[]>? unprotect = null)
    {
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _identity = identity ?? throw new ArgumentNullException(nameof(identity));
        _monotonicClockUs = monotonicClockUs ?? DefaultMonotonicUs;
        _wallClock = wallClock ?? (() => DateTimeOffset.UtcNow);
        if (protect is not null && unprotect is not null)
        {
            _protect = protect;
            _unprotect = unprotect;
        }
        else
        {
            byte[] key = RandomNumberGenerator.GetBytes(32);
            _protect = plain => SealEphemeral(key, plain);
            _unprotect = cipher => OpenEphemeral(key, cipher);
        }
    }

    private static long DefaultMonotonicUs() =>
        Math.Max(1L, (long)(Stopwatch.GetTimestamp() * 1_000_000.0 / Stopwatch.Frequency));

    private static byte[] SealEphemeral(byte[] key, byte[] plain)
    {
        byte[] nonce = RandomNumberGenerator.GetBytes(12);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[16];
        using var gcm = new AesGcm(key, 16);
        gcm.Encrypt(nonce, plain, cipher, tag);
        byte[] output = new byte[28 + cipher.Length];
        nonce.CopyTo(output, 0);
        tag.CopyTo(output, 12);
        cipher.CopyTo(output, 28);
        return output;
    }

    private static byte[] OpenEphemeral(byte[] key, byte[] wrapped)
    {
        if (wrapped.Length < 29) throw new InvalidDataException("Invalid protected PAKE verifier payload");
        byte[] plain = new byte[wrapped.Length - 28];
        using var gcm = new AesGcm(key, 16);
        gcm.Decrypt(wrapped.AsSpan(0, 12), wrapped.AsSpan(28), wrapped.AsSpan(12, 16), plain);
        return plain;
    }

    public ProtocolAuthorizationMode SelectedMode
    {
        get { lock (_gate) return _selectedMode; }
    }

    public void SetSelectedMode(ProtocolAuthorizationMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        lock (_gate) _selectedMode = mode;
    }

    public byte[] ReadPublicKey() => _identity.ReadPublicKey();
    public byte[] Sign(byte[] publicKey, ReadOnlyMemory<byte> exactMessage) => _identity.Sign(publicKey, exactMessage);

    public bool ConsumeInvitation(ProtocolInvitationUse use, long nowUnixSeconds)
    {
        byte modeByte = use.Mode == ProtocolAuthorizationMode.Temporary ? (byte)2 : (byte)1;
        return Evaluate(use.VerifiedPeer, 1, use.Mode) is not null &&
            _state.TryConsumeQrInvitation(
                new(use.Id, use.VerifiedPeer.Value, use.Attempt, use.BindingDigest, modeByte, use.ExpiresAtUnixSeconds),
                nowUnixSeconds);
    }

    public long? Evaluate(PeerId verifiedPeer) => Evaluate(verifiedPeer, 1, ProtocolAuthorizationMode.LongTerm);

    public long? Evaluate(PeerId verifiedPeer, byte entry, ProtocolAuthorizationMode mode)
    {
        var current = _state.GetSnapshot();
        if (verifiedPeer.Value == current.LocalPeer ||
            current.Peers.Any(peer => peer.Id == verifiedPeer.Value && peer.Policy == RememberedPeerPolicy.Revoked))
            return null;

        if (mode == ProtocolAuthorizationMode.LongTerm)
        {
            // MP02-P15.2: An already domain-owned device NEVER grants LongTerm/isAdmin/domain enrollment via unpaired/fixed-code entries.
            if (current.TrustDomain is not null) return null;
            lock (_gate)
            {
                if (_temporaryByPeer.TryGetValue(verifiedPeer, out var temp) && temp.Window.IsActive && entry == 4)
                    return null;
            }
            return Math.Max(1L, current.Revision);
        }

        if (mode == ProtocolAuthorizationMode.Temporary)
        {
            if (entry == 4)
            {
                lock (_gate)
                {
                    if (!_temporaryByPeer.TryGetValue(verifiedPeer, out var temp) || !temp.Window.IsActive)
                        return null;
                }
            }
            else
            {
                // Temporary and LongTerm do not silently mix over an active confirmed LongTerm peer without explicit revocation/forget.
                if (current.Admissions?.Any(a => a.Confirmed && a.LocalPeer == current.LocalPeer && a.RemotePeer == verifiedPeer.Value) == true)
                    return null;
            }
            return Math.Max(1L, current.Revision);
        }

        return null;
    }

    public Func<Func<bool>>? Stage(ProtocolAdmissionEvidence evidence) => Stage(evidence, 1);

    public Func<Func<bool>>? Stage(ProtocolAdmissionEvidence evidence, byte entry)
    {
        if (Evaluate(evidence.VerifiedPeer, entry, ProtocolAuthorizationMode.LongTerm) is null) return null;
        var pending = _state.StageLongTermAdmission(new(evidence.Instance, evidence.LogicalSession,
            evidence.LocalPeer.Value, evidence.VerifiedPeer.Value, evidence.IdentityAlgorithm, evidence.PublicKey,
            evidence.BindingDigest, evidence.MechanismDigest, evidence.Authorization, evidence.Revision,
            evidence.Deadline, evidence.PermissionDigest, false));
        return () =>
        {
            _state.ConfirmLongTermAdmission(pending);
            return () => _state.IsCurrentConfirmedAdmission(pending);
        };
    }

    public Action? StageTemporary(ProtocolAdmissionEvidence evidence, byte entry,
        Action<Func<bool>, Func<ulong?>> bindLifetime)
    {
        if (Evaluate(evidence.VerifiedPeer, entry, ProtocolAuthorizationMode.Temporary) is null) return null;
        var logicalSessionId = SessionId.Parse(evidence.LogicalSession);
        return () =>
        {
            if (Evaluate(evidence.VerifiedPeer, entry, ProtocolAuthorizationMode.Temporary) is null)
                throw new InvalidOperationException("Temporary admission policy rejected commit");
            TemporaryEntry record;
            lock (_gate)
            {
                if (_temporaryByPeer.TryGetValue(evidence.VerifiedPeer, out var previous))
                    previous.Window.Revoke();
                var window = new TemporaryAuthorization(evidence.VerifiedPeer, logicalSessionId, _monotonicClockUs);
                record = new TemporaryEntry(
                    evidence.LogicalSession,
                    logicalSessionId,
                    evidence.VerifiedPeer,
                    evidence.IdentityAlgorithm,
                    evidence.PublicKey,
                    evidence.Authorization,
                    evidence.Revision,
                    evidence.PermissionDigest,
                    window);
                _temporaryByPeer[evidence.VerifiedPeer] = record;
            }
            bindLifetime(() => IsTemporaryCurrentSafe(record), () => (ulong?)record.Window.DeadlineUs);
        };
    }

    public ProtocolConfirmedAdmission? ResolveReconnect(PeerId? expectedPeer, string? logicalSession = null) =>
        ResolveReconnect(expectedPeer, logicalSession, null);

    public ProtocolConfirmedAdmission? ResolveReconnect(PeerId? expectedPeer, string? logicalSession,
        ProtocolAuthorizationMode? requiredMode)
    {
        if (expectedPeer is null && string.IsNullOrEmpty(logicalSession)) return null;
        var current = _state.GetSnapshot();

        if (requiredMode is null or ProtocolAuthorizationMode.LongTerm)
        {
            if (current.TrustDomain is null && current.Admissions is { Count: > 0 } admissions)
            {
                var matched = admissions.LastOrDefault(item =>
                    item.Confirmed && item.LocalPeer == current.LocalPeer && item.RemotePeer != current.LocalPeer &&
                    item.IdentityAlgorithm == 1 && item.PublicKey.Length == 64 && item.GrantRevision > 0 &&
                    (expectedPeer is not { } peer || item.RemotePeer == peer.Value) &&
                    (logicalSession is null || item.LogicalSession == logicalSession) &&
                    !current.Peers.Any(known => known.Id == item.RemotePeer && known.Policy == RememberedPeerPolicy.Revoked));
                if (matched is not null)
                {
                    return new(matched.LogicalSession, PeerId.Parse(matched.RemotePeer),
                        matched.IdentityAlgorithm, matched.PublicKey, matched.Authorization, matched.GrantRevision,
                        matched.GrantDeadline, matched.PermissionDigest, ProtocolAuthorizationMode.LongTerm);
                }
            }
        }

        if (requiredMode is null or ProtocolAuthorizationMode.Temporary)
        {
            lock (_gate)
            {
                TemporaryEntry? temp = null;
                if (expectedPeer is { } peer)
                {
                    _temporaryByPeer.TryGetValue(peer, out temp);
                }
                else if (logicalSession is not null)
                {
                    temp = _temporaryByPeer.Values.FirstOrDefault(item => item.LogicalSession == logicalSession);
                }

                if (temp is not null &&
                    (logicalSession is null || temp.LogicalSession == logicalSession) &&
                    IsTemporaryCurrent(temp, current))
                {
                    ulong deadlineUs = temp.Window.DeadlineUs is long stamped ? checked((ulong)stamped) : ulong.MaxValue;
                    return new(temp.LogicalSession, temp.VerifiedPeer, temp.IdentityAlgorithm, temp.PublicKey,
                        temp.Authorization, temp.Revision, deadlineUs.ToString("x16"), temp.PermissionDigest,
                        ProtocolAuthorizationMode.Temporary);
                }
            }
        }

        return null;
    }

    public Func<Func<bool>>? StageReconnect(ProtocolConfirmedAdmission admission)
    {
        if (admission.Mode != ProtocolAuthorizationMode.LongTerm || !IsReconnectCurrent(admission)) return null;
        return () =>
        {
            if (!IsReconnectCurrent(admission))
                throw new InvalidOperationException("Admission confirmation has no live authority");
            return () => IsReconnectCurrentSafe(admission);
        };
    }

    public Action? StageTemporaryReconnect(ProtocolConfirmedAdmission admission, Func<ulong> nowUs,
        Action<Func<bool>, Func<ulong?>> bindLifetime)
    {
        if (admission.Mode != ProtocolAuthorizationMode.Temporary) return null;
        TemporaryEntry? entry;
        lock (_gate)
        {
            if (!_temporaryByPeer.TryGetValue(admission.VerifiedPeer, out entry) ||
                entry.LogicalSession != admission.LogicalSession ||
                entry.Authorization != admission.Authorization ||
                entry.PublicKey != admission.PublicKey ||
                entry.Revision != admission.Revision ||
                !IsTemporaryCurrentSafe(entry))
                return null;
        }

        return () =>
        {
            long generation = Interlocked.Increment(ref entry.ReconnectGeneration);
            long completedAt = checked((long)nowUs());
            if (!IsTemporaryCurrentSafe(entry) ||
                !entry.Window.RecordVerifiedReconnect(entry.VerifiedPeer, entry.LogicalSessionId, generation, completedAt))
            {
                entry.Window.Revoke();
                throw new InvalidOperationException("Temporary authorization is no longer active");
            }
            bindLifetime(() => IsTemporaryCurrentSafe(entry), () => (ulong?)entry.Window.DeadlineUs);
        };
    }

    public void ProvisionPakeVerifier(ReadOnlyMemory<byte> parameters, PakeVerifierSecret verifierRecord)
    {
        ArgumentNullException.ThrowIfNull(verifierRecord);
        if (parameters.Length is < 46 or > 301 || parameters.Span[..16].IndexOfAnyExcept((byte)0) < 0)
            throw new ArgumentException("Invalid PAKE registration parameters", nameof(parameters));
        byte[] paramCopy = parameters.ToArray();
        string registration = Convert.ToHexStringLower(paramCopy.AsSpan(0, 16));
        string digest = Convert.ToHexStringLower(SHA256.HashData(paramCopy));
        verifierRecord.UseRecordBytes(record =>
        {
            _state.StorePakeVerifierRecord(registration, digest, record, _protect);
            return true;
        });
        lock (_gate) _pakeParameters[registration] = paramCopy;
    }

    public PakeVerificationWindowSnapshot OpenPakeWindow(string registrationId, ProtocolAuthorizationMode allowedMode,
        int durationSeconds, int maxAttempts)
    {
        if (!Enum.IsDefined(allowedMode)) throw new ArgumentOutOfRangeException(nameof(allowedMode));
        if (durationSeconds is < 1 or > 900) throw new ArgumentOutOfRangeException(nameof(durationSeconds));
        if (maxAttempts is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(maxAttempts));
        if (allowedMode == ProtocolAuthorizationMode.LongTerm && _state.GetSnapshot().TrustDomain is not null)
            throw new InvalidOperationException("An already domain-owned device cannot open a LongTerm PAKE enrollment window.");

        byte[] parameters;
        lock (_gate)
        {
            if (!_pakeParameters.TryGetValue(registrationId, out var existing))
                throw new InvalidOperationException("PAKE verifier parameters have not been provisioned for this registration.");
            parameters = existing;
        }

        long nowSec = _wallClock().ToUnixTimeSeconds();
        long expiresSec = checked(nowSec + durationSeconds);
        string windowId = _state.BeginPakeVerification(registrationId, nowSec, expiresSec, maxAttempts);
        var entry = new PakeWindowEntry(registrationId, windowId, allowedMode, expiresSec, maxAttempts, parameters);
        lock (_gate) _pakeWindows[registrationId] = entry;
        return new PakeVerificationWindowSnapshot(registrationId, windowId, allowedMode, expiresSec, maxAttempts);
    }

    public ProtocolPakeVerifierBinding? ResolvePakeVerifier(string registrationId, ProtocolAuthorizationMode mode)
    {
        if (mode == ProtocolAuthorizationMode.LongTerm && _state.GetSnapshot().TrustDomain is not null)
            return null;
        PakeWindowEntry? window;
        lock (_gate)
        {
            if (!_pakeWindows.TryGetValue(registrationId, out window)) return null;
        }
        long nowSec = _wallClock().ToUnixTimeSeconds();
        if (window.AllowedMode != mode || nowSec >= window.ExpiresUnixSeconds)
            return null;
        return new ProtocolPakeVerifierBinding(
            window.Parameters,
            window.AllowedMode,
            (request, parametersDigest, use) =>
                Evaluate(request.VerifiedPeer, 3, mode) is not null &&
                _state.WithPakeVerifierRecord(
                    request.RegistrationId,
                    parametersDigest,
                    window.WindowId,
                    request.Attempt,
                    _wallClock().ToUnixTimeSeconds(),
                    _unprotect,
                    use));
    }

    public void RegisterSasPrompt(ProtocolSasConfirmationProposal proposal)
    {
        string formatted = $"{proposal.Digits.First:D4}-{proposal.Digits.Second:D4}-{proposal.Digits.Third:D4}";
        lock (_gate)
        {
            if (_sasPrompts.Count >= 64) _sasPrompts.Clear();
            _sasPrompts[proposal.PromptId] = new SasPromptEntry(proposal, formatted);
        }
    }

    public void RemoveSasPrompt(Guid promptId)
    {
        lock (_gate) _sasPrompts.Remove(promptId);
    }

    public async Task<bool> RespondSasAsync(Guid promptId, bool accept, CancellationToken token)
    {
        SasPromptEntry? entry;
        lock (_gate)
        {
            if (!_sasPrompts.TryGetValue(promptId, out entry)) return false;
            if (accept) entry.LocalConfirmed = true;
            else _sasPrompts.Remove(promptId);
        }
        return await entry.Proposal.RespondAsync(accept, token).ConfigureAwait(false);
    }

    public void RevokeTemporaryPeer(PeerId peer)
    {
        lock (_gate)
        {
            if (_temporaryByPeer.Remove(peer, out var entry))
                entry.Window.Revoke();
        }
    }

    public PairingAdmissionSnapshot CaptureSnapshot(IReadOnlyList<SessionAuthorizationProjectionSnapshot> sessions)
    {
        long nowUs = _monotonicClockUs();
        long nowSec = _wallClock().ToUnixTimeSeconds();
        NextCoreStateSnapshot? stateSnapshot = null;
        try { stateSnapshot = _state.GetSnapshot(); } catch { }

        lock (_gate)
        {
            var prompts = _sasPrompts.Values
                .Select(item => new SasConfirmationPromptSnapshot(
                    item.Proposal.PromptId,
                    item.Proposal.VerifiedPeer,
                    item.VerificationDigits,
                    item.Proposal.Digits.First,
                    item.Proposal.Digits.Second,
                    item.Proposal.Digits.Third,
                    item.Proposal.Mode,
                    item.Proposal.Incoming,
                    item.LocalConfirmed))
                .ToArray();

            var windows = _pakeWindows.Values
                .Where(w => w.ExpiresUnixSeconds > nowSec)
                .Select(w => new PakeVerificationWindowSnapshot(
                    w.RegistrationId,
                    w.WindowId,
                    w.AllowedMode,
                    w.ExpiresUnixSeconds,
                    w.MaxAttempts))
                .ToArray();

            var temporaries = _temporaryByPeer.Values
                .Select(t =>
                {
                    bool active = stateSnapshot is not null && IsTemporaryCurrent(t, stateSnapshot);
                    long? deadline = t.Window.DeadlineUs;
                    long? remaining = active && deadline is long cutoff ? Math.Max(0L, cutoff - nowUs) : (deadline.HasValue ? 0L : null);
                    return new TemporaryPeerAuthorizationSnapshot(
                        t.VerifiedPeer,
                        t.LogicalSessionId,
                        active,
                        deadline.HasValue,
                        deadline,
                        remaining);
                })
                .ToArray();

            return new PairingAdmissionSnapshot(
                _selectedMode,
                Array.AsReadOnly(prompts),
                Array.AsReadOnly(windows),
                Array.AsReadOnly(temporaries),
                Array.AsReadOnly(sessions.ToArray()));
        }
    }

    private bool IsTemporaryCurrent(TemporaryEntry entry, NextCoreStateSnapshot current) =>
        entry.Window.IsActive &&
        entry.VerifiedPeer.Value != current.LocalPeer &&
        !current.Peers.Any(peer => peer.Id == entry.VerifiedPeer.Value && peer.Policy == RememberedPeerPolicy.Revoked);

    private bool IsTemporaryCurrentSafe(TemporaryEntry entry)
    {
        try { return IsTemporaryCurrent(entry, _state.GetSnapshot()); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { return false; }
    }

    private bool IsReconnectCurrent(ProtocolConfirmedAdmission admission)
    {
        var current = _state.GetSnapshot();
        return current.TrustDomain is null &&
            !current.Peers.Any(peer => peer.Id == admission.VerifiedPeer.Value && peer.Policy == RememberedPeerPolicy.Revoked) &&
            current.Admissions?.Any(item =>
                item.Confirmed && item.LocalPeer == current.LocalPeer &&
                item.LogicalSession == admission.LogicalSession &&
                item.RemotePeer == admission.VerifiedPeer.Value &&
                item.IdentityAlgorithm == admission.IdentityAlgorithm &&
                item.PublicKey == admission.PublicKey &&
                item.Authorization == admission.Authorization &&
                item.GrantRevision == admission.Revision &&
                item.GrantDeadline == admission.Deadline &&
                item.PermissionDigest == admission.PermissionDigest) == true;
    }

    private bool IsReconnectCurrentSafe(ProtocolConfirmedAdmission admission)
    {
        try { return IsReconnectCurrent(admission); }
        catch (Exception error) when (error is ObjectDisposedException or InvalidOperationException) { return false; }
    }
}
