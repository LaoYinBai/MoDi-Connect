using System.Security.Cryptography;
using System.Text;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Encodes the approved dynamic invitation carrier inside the protocol adapter.</summary>
internal static class ProtocolInvitationCarrier
{
    internal const string Prefix = "modi://pair/1/";
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static byte[] Encode(PeerId peer, byte[] publicKey, byte[] id, byte[] secret, long expires,
        IReadOnlyList<ProtocolInvitationEndpoint> endpoints, byte mode = 1)
    {
        byte[] target = Convert.FromHexString(peer.Value);
        if (target.Length != 32 || publicKey.Length != 32 || id.Length != 16 || secret.Length != 32 ||
            expires <= 0 || mode is not (1 or 2) || endpoints.Count is < 1 or > 8 || endpoints.Distinct().Count() != endpoints.Count)
            throw new ArgumentException("Invalid invitation fields");
        var hints = endpoints.Select(item => (
            Provider: Utf8.GetBytes(item.Provider.Value),
            Address: Utf8.GetBytes(item.Endpoint.Value))).ToArray();
        int length = 127 + hints.Sum(item => 4 + item.Provider.Length + item.Address.Length);
        if (length > 4096 || hints.Any(item => item.Provider.Length is < 1 or > 64 ||
            item.Address.Length is < 1 or > 512))
            throw new ArgumentException("Invalid invitation endpoint size");

        byte[] carrier = new byte[length];
        try
        {
            using var stream = new MemoryStream(carrier);
            using var writer = new BinaryWriter(stream);
            writer.Write((byte)1);
            writer.Write(target);
            writer.Write((ushort)1);
            writer.Write((ushort)publicKey.Length);
            writer.Write(publicKey);
            writer.Write(id);
            writer.Write(secret);
            writer.Write(expires);
            writer.Write(mode);
            writer.Write((byte)hints.Length);
            foreach (var (provider, address) in hints)
            {
                writer.Write((ushort)provider.Length);
                writer.Write(provider);
                writer.Write((ushort)address.Length);
                writer.Write(address);
            }
            return carrier;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(carrier);
            throw;
        }
    }

    internal static string Present(byte[] carrier) => Prefix + Convert.ToBase64String(carrier)
        .TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // The caller has already checked the canonical presentation with the native decoder.
    internal static byte[] BorrowScanMaterial(string presentation, long unixSeconds)
    {
        ReadOnlySpan<char> encoded = presentation.AsSpan(Prefix.Length);
        Span<char> base64 = stackalloc char[(encoded.Length + 3) / 4 * 4];
        byte[] material = new byte[sizeof(long) + encoded.Length * 6 / 8];
        try
        {
            for (int i = 0; i < encoded.Length; i++)
                base64[i] = encoded[i] switch { '-' => '+', '_' => '/', var c => c };
            base64[encoded.Length..].Fill('=');
            if (!Convert.TryFromBase64Chars(base64, material.AsSpan(sizeof(long)), out int count) ||
                count != material.Length - sizeof(long))
                throw new FormatException("Invalid invitation presentation");
            System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(material, unixSeconds);
            return material;
        }
        catch
        {
            CryptographicOperations.ZeroMemory(material);
            throw;
        }
        finally { base64.Clear(); }
    }
}
