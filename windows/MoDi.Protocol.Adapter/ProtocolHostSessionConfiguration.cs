namespace MoDi.Protocol.Adapter;

/// <summary>Encodes the host configuration passed to the native ABI's Session owner.</summary>
internal static class ProtocolHostSessionConfiguration
{
    internal static byte[] Encode(bool incoming, byte entry, byte mode, ReadOnlySpan<byte> localPeer,
        ReadOnlySpan<byte> expectedPeer, ReadOnlySpan<byte> logicalSession, ReadOnlySpan<byte> instance,
        ReadOnlySpan<byte> identityReference, ReadOnlySpan<byte> publicKey, ReadOnlySpan<byte> targetPin,
        ReadOnlySpan<byte> pathGrant, ReadOnlySpan<byte> attempt, ulong grantVersion = 1)
    {
        if (entry is < 1 or > 4 || mode is < 1 or > 2 || localPeer.Length != 32 ||
            expectedPeer.Length is not (0 or 32) || logicalSession.Length != 16 || instance.Length != 16 ||
            identityReference.Length is < 1 or > 128 || publicKey.Length != 32 ||
            targetPin.Length is not (0 or 16 or 32 or 48) || pathGrant.Length != 16 || attempt.Length != 16 ||
            grantVersion == 0)
            throw new ArgumentException("Invalid native Session configuration");

        using var buffer = new MemoryStream(150 + expectedPeer.Length + identityReference.Length + targetPin.Length);
        using var writer = new BinaryWriter(buffer);
        writer.Write((ushort)1);
        writer.Write(incoming ? (byte)1 : (byte)0);
        writer.Write(entry);
        writer.Write(mode);
        writer.Write(localPeer);
        writer.Write(expectedPeer.IsEmpty ? (byte)0 : (byte)1);
        writer.Write(expectedPeer);
        writer.Write(logicalSession);
        writer.Write(instance);
        writer.Write((ushort)identityReference.Length);
        writer.Write(identityReference);
        writer.Write((ushort)publicKey.Length);
        writer.Write(publicKey);
        writer.Write((ushort)targetPin.Length);
        writer.Write(targetPin);
        writer.Write(pathGrant);
        writer.Write(grantVersion);
        writer.Write(attempt);
        writer.Write((ushort)0);
        return buffer.ToArray();
    }
}
