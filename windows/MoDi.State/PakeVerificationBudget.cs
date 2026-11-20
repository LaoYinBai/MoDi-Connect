namespace MoDi.State;

/// <summary>Verifier attempt reservations. Only the local enrollment owner can open a new fixed window.</summary>
internal static class PakeVerificationBudget
{
    private const int MaximumRegistrations = 128, MaximumAttempts = 5, MaximumWindowSeconds = 900;
    private const int HeaderBytes = 39, AttemptBytes = 16;
    private sealed record Window(string Id, long ObservedAt, long ExpiresAt, byte Allowance, string[] Attempts);

    internal static string Begin(string directory, string registration, long now, long expires, int allowance)
    {
        if (!IsId(registration) || now <= 0 || expires <= now || expires - now > MaximumWindowSeconds ||
            allowance is < 1 or > MaximumAttempts)
            throw new ArgumentException("Invalid PAKE verification window");
        var path = Path.Combine(directory, $"pake-{registration}.bin");
        var prior = Read(path);
        if (prior is not null && (now < prior.ObservedAt || now < prior.ExpiresAt))
            throw new InvalidOperationException("The previous PAKE verification window is still fixed");
        if (prior is null && Directory.EnumerateFiles(directory, "pake-*.bin").Take(MaximumRegistrations).Count() == MaximumRegistrations)
            throw new InvalidOperationException("PAKE registration budget exhausted");
        var next = new Window(Guid.NewGuid().ToString("N"), now, expires, (byte)allowance, []);
        Write(path, next);
        return next.Id;
    }

    internal static bool TryReserve(string directory, string registration, string window, string attempt, long now)
    {
        if (!IsId(registration) || !IsId(window) || !IsId(attempt) || now <= 0) return false;
        var path = Path.Combine(directory, $"pake-{registration}.bin");
        var current = Read(path);
        if (current is null || current.Id != window || now < current.ObservedAt) return false;
        if (now >= current.ExpiresAt)
        {
            if (current.ObservedAt < current.ExpiresAt) Write(path, current with { ObservedAt = now });
            return false;
        }
        if (current.Attempts.Length == current.Allowance || current.Attempts.Contains(attempt, StringComparer.Ordinal))
            return false;
        Write(path, current with { ObservedAt = now, Attempts = [.. current.Attempts, attempt] });
        return true;
    }

    internal static bool IsId(string? value) => value is { Length: 32 } &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && value.Any(c => c != '0');

    private static Window? Read(string path)
    {
        NextCoreStateStore.CheckNoLinks(path);
        if (!File.Exists(path)) return null;
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = new BinaryReader(input);
        if (input.Length is < HeaderBytes or > HeaderBytes + MaximumAttempts * AttemptBytes ||
            !reader.ReadBytes(4).AsSpan().SequenceEqual("MPRG"u8) || reader.ReadByte() != 1)
            throw new InvalidDataException("Invalid PAKE verification ledger");
        string id = Convert.ToHexStringLower(reader.ReadBytes(16));
        long observed = reader.ReadInt64(), expires = reader.ReadInt64();
        byte allowance = reader.ReadByte(), count = reader.ReadByte();
        if (!IsId(id) || observed <= 0 || expires <= 0 || expires - observed > MaximumWindowSeconds ||
            allowance is < 1 or > MaximumAttempts || count > allowance || input.Length != HeaderBytes + count * AttemptBytes)
            throw new InvalidDataException("Invalid PAKE verification budget");
        var attempts = Enumerable.Range(0, count).Select(_ => Convert.ToHexStringLower(reader.ReadBytes(AttemptBytes))).ToArray();
        if (attempts.Any(item => !IsId(item)) || attempts.Distinct(StringComparer.Ordinal).Count() != count)
            throw new InvalidDataException("Invalid PAKE attempt evidence");
        return new(id, observed, expires, allowance, attempts);
    }

    private static void Write(string path, Window window)
    {
        using var data = new MemoryStream(HeaderBytes + window.Attempts.Length * AttemptBytes);
        using var writer = new BinaryWriter(data);
        writer.Write("MPRG"u8);
        writer.Write((byte)1);
        writer.Write(Convert.FromHexString(window.Id));
        writer.Write(window.ObservedAt);
        writer.Write(window.ExpiresAt);
        writer.Write(window.Allowance);
        writer.Write((byte)window.Attempts.Length);
        foreach (var attempt in window.Attempts) writer.Write(Convert.FromHexString(attempt));
        NextCoreStateStore.CheckNoLinks(path + ".new");
        if (File.Exists(path + ".new")) File.Delete(path + ".new");
        NextCoreStateStore.WriteOwnedDocument(path, data.ToArray());
    }
}
