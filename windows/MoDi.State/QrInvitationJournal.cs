namespace MoDi.State;

/// <summary>The exact scope an authenticated QR responder asks its local invitation owner to settle.</summary>
public sealed record QrInvitationUse(string InvitationId, string VerifiedPeer, string Attempt, string BindingDigest,
    byte Mode, long ExpiresAt)
{
    internal bool IsValid() => IsId(InvitationId) && IsId(Attempt) &&
        StoredTrustDomain.IsFingerprint(VerifiedPeer) && StoredTrustDomain.IsFingerprint(BindingDigest) &&
        Mode is 1 or 2 && ExpiresAt > 0;

    private static bool IsId(string? value) => value is { Length: 32 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && value.Any(c => c != '0');
}

/// <summary>Bounded consumption receipts under the same exclusive profile owner as the trust state.</summary>
internal static class QrInvitationJournal
{
    private const int HeaderBytes = 15, ReceiptBytes = 105, MaximumReceipts = 256;
    private const int MaximumLifetimeSeconds = 900;

    internal static bool TryConsume(string path, QrInvitationUse use, long now)
    {
        if (!use.IsValid() || now <= 0 || use.ExpiresAt <= now || use.ExpiresAt - now > MaximumLifetimeSeconds)
            return false;
        var (observed, receipts) = Read(path);
        if (now < observed) return false;
        var previous = receipts.Find(item => item.InvitationId == use.InvitationId);
        if (previous is not null) return previous == use;
        receipts.RemoveAll(item => item.ExpiresAt <= now);
        if (receipts.Count == MaximumReceipts) return false;
        receipts.Add(use);
        using var data = new MemoryStream(HeaderBytes + receipts.Count * ReceiptBytes);
        using var writer = new BinaryWriter(data);
        writer.Write("MQRC"u8);
        writer.Write((byte)1);
        writer.Write(now);
        writer.Write((ushort)receipts.Count);
        foreach (var item in receipts)
        {
            writer.Write(Convert.FromHexString(item.InvitationId));
            writer.Write(Convert.FromHexString(item.VerifiedPeer));
            writer.Write(Convert.FromHexString(item.Attempt));
            writer.Write(Convert.FromHexString(item.BindingDigest));
            writer.Write(item.Mode);
            writer.Write(item.ExpiresAt);
        }
        // A .new file precedes move/acknowledgement. The committed ledger remains authoritative.
        NextCoreStateStore.CheckNoLinks(path + ".new");
        if (File.Exists(path + ".new")) File.Delete(path + ".new");
        NextCoreStateStore.WriteOwnedDocument(path, data.ToArray());
        return true;
    }

    private static (long Observed, List<QrInvitationUse> Receipts) Read(string path)
    {
        NextCoreStateStore.CheckNoLinks(path);
        if (!File.Exists(path)) return (0, []);
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(input);
        if (input.Length is < HeaderBytes or > HeaderBytes + MaximumReceipts * ReceiptBytes ||
            !reader.ReadBytes(4).AsSpan().SequenceEqual("MQRC"u8) || reader.ReadByte() != 1)
            throw new InvalidDataException("Invalid QR consumption ledger");
        long observed = reader.ReadInt64();
        int count = reader.ReadUInt16();
        if (observed <= 0 || count is < 1 or > MaximumReceipts || input.Length != HeaderBytes + count * ReceiptBytes)
            throw new InvalidDataException("Invalid QR consumption budget");
        List<QrInvitationUse> receipts = new(count);
        HashSet<string> ids = new(StringComparer.Ordinal);
        for (int index = 0; index < count; index++)
        {
            var item = new QrInvitationUse(ReadHex(16), ReadHex(32), ReadHex(16), ReadHex(32), reader.ReadByte(), reader.ReadInt64());
            if (!item.IsValid() || item.ExpiresAt <= observed || item.ExpiresAt - observed > MaximumLifetimeSeconds || !ids.Add(item.InvitationId))
                throw new InvalidDataException("Invalid QR consumption evidence");
            receipts.Add(item);
        }
        return (observed, receipts);
        string ReadHex(int bytes) => Convert.ToHexStringLower(reader.ReadBytes(bytes));
    }
}
