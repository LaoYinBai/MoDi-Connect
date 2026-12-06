using System.Buffers.Binary;
using System.Security.Cryptography;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Owns local invitations until their scope ends, they expire, or they are durably consumed.</summary>
internal sealed class ProtocolInvitationIssuer(
    PeerId peer, Func<byte[]> readPublicKey, Func<DateTimeOffset> clock)
{
    private sealed record Entry(byte[] Carrier, long Expiry, byte Mode);
    private readonly object _gate = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    internal ProtocolInvitationDocument Issue(IReadOnlyList<ProtocolInvitationEndpoint> endpoints,
        DateTimeOffset expires, IResourceScope scope, ProtocolAuthorizationMode mode = ProtocolAuthorizationMode.LongTerm)
    {
        long now = clock().ToUnixTimeSeconds(), expiry = expires.ToUnixTimeSeconds();
        if (expiry <= now || expiry - now > 600) throw new ArgumentOutOfRangeException(nameof(expires));
        byte modeByte = mode == ProtocolAuthorizationMode.Temporary ? (byte)2 : (byte)1;
        byte[] id = Guid.NewGuid().ToByteArray(bigEndian: true);
        byte[] secret = RandomNumberGenerator.GetBytes(32);
        string key = Convert.ToHexStringLower(id);
        byte[] carrier;
        try { carrier = ProtocolInvitationCarrier.Encode(peer, readPublicKey(), id, secret, expiry, endpoints, modeByte); }
        finally { CryptographicOperations.ZeroMemory(secret); }

        lock (_gate)
        {
            try
            {
                Prune(now);
                if (_entries.Count >= 128) throw new InvalidOperationException("Invitation capacity exceeded");
                scope.Defer(() => { Revoke(key); return ValueTask.CompletedTask; });
                scope.Run(async token =>
                {
                    try { await Task.Delay(expires - DateTimeOffset.FromUnixTimeSeconds(now), token).ConfigureAwait(false); }
                    finally { Revoke(key); }
                });
                var presentation = ProtocolInvitationCarrier.Present(carrier);
                _entries.Add(key, new(carrier, expiry, modeByte));
                return new(presentation, DateTimeOffset.FromUnixTimeSeconds(expiry));
            }
            catch
            {
                CryptographicOperations.ZeroMemory(carrier);
                throw;
            }
        }
    }

    internal byte[]? BorrowMaterial(string registration, byte? expectedMode = null)
    {
        lock (_gate)
        {
            long now = clock().ToUnixTimeSeconds();
            Prune(now);
            if (!_entries.TryGetValue(registration, out var entry) ||
                (expectedMode is { } mode && entry.Mode != mode)) return null;
            byte[] material = new byte[sizeof(long) + entry.Carrier.Length];
            BinaryPrimitives.WriteInt64LittleEndian(material, now);
            entry.Carrier.CopyTo(material, sizeof(long));
            return material;
        }
    }

    internal bool Consume(ProtocolHostPairingRequest request, Func<ProtocolHostPairingRequest, long, long, bool> persist)
    {
        lock (_gate)
        {
            long now = clock().ToUnixTimeSeconds();
            Prune(now);
            if (!_entries.TryGetValue(request.RegistrationId, out var entry) ||
                !persist(request, entry.Expiry, now)) return false;
            Revoke(request.RegistrationId);
            return true;
        }
    }

    internal void RevokeAll()
    {
        lock (_gate)
        {
            foreach (var entry in _entries.Values) CryptographicOperations.ZeroMemory(entry.Carrier);
            _entries.Clear();
        }
    }

    private void Prune(long now)
    {
        foreach (string id in _entries.Where(item => item.Value.Expiry <= now).Select(item => item.Key).ToArray())
            Revoke(id);
    }

    private void Revoke(string id)
    {
        lock (_gate)
            if (_entries.Remove(id, out var entry)) CryptographicOperations.ZeroMemory(entry.Carrier);
    }
}
