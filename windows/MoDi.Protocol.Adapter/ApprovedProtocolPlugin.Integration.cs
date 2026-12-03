#if MODI_PROTOCOL_INTEGRATION
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MoDi.App.Contracts.Connectivity;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

public sealed partial class ApprovedProtocolPlugin
{
    private static readonly Lazy<bool> IntegrationResolver = new(ResolveIntegrationNative);

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static IdentityCrypto CreateIdentityCrypto() => new(
        seed => HostIdentityCrypto.PublicKey(seed),
        key => HostIdentityCrypto.InitialPeerId(key),
        (seed, message) => HostIdentityCrypto.Sign(seed, message.Span));

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ProtocolInvitationTarget PreviewIntegrationInvitation(string presentation, DateTimeOffset now)
    {
        var preview = ProtocolSession.InspectInvitationPresentation(presentation, checked((ulong)now.ToUnixTimeSeconds()), 600);
        if (preview.IdentityAlgorithm != 1 || preview.IdentityKey.Length != 32 ||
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
            DateTimeOffset.FromUnixTimeSeconds(checked((long)preview.ExpiresUnixSeconds)));
    }

    private static string CandidateDigest(JsonElement root, string file) =>
        root.GetProperty("files").EnumerateArray().Single(entry => entry.GetProperty("file").GetString() == file)
            .GetProperty("sha256").GetString() ?? throw new InvalidDataException("Missing integration candidate digest");

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyIntegrationArtifact(JsonElement root, ProtocolAvailability expected)
    {
        if (root.GetProperty("apiVersion").GetInt32() != 1 || root.GetProperty("abiVersion").GetInt32() != 1 ||
            root.GetProperty("wireAvailable").GetBoolean() || root.GetProperty("releaseApproved").GetBoolean())
            throw new InvalidDataException("Unsupported integration candidate profile");
        var binding = typeof(ProtocolSession).Assembly;
        var identity = binding.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(item => item.Key, item => item.Value);
        if (binding.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion != expected.ArtifactVersion ||
            identity.GetValueOrDefault("MoDiProtocolCommit") != expected.SourceCommit ||
            identity.GetValueOrDefault("MoDiProtocolVectorSha256") != expected.VectorSha256)
            throw new InvalidDataException("Integration binding identity differs from the approved candidate");

        using var input = typeof(ApprovedProtocolPlugin).Assembly.GetManifestResourceStream("integration-protocol-lifecycle.json")
            ?? throw new InvalidDataException("Missing integration candidate lifecycle vector");
        using var buffer = new MemoryStream();
        input.CopyTo(buffer);
        var vector = buffer.ToArray();
        if (Convert.ToHexString(SHA256.HashData(vector)) != expected.VectorSha256)
            throw new InvalidDataException("Integration lifecycle vector digest mismatch");

        var hash = CandidateDigest(root, "modi_protocol.dll");
        using var native = File.OpenRead(Path.Combine(AppContext.BaseDirectory, "modi_protocol.dll"));
        if (Convert.ToHexString(SHA256.HashData(native)) != hash)
            throw new InvalidDataException("Integration native library digest mismatch");
        _ = IntegrationResolver.Value;
        using var document = JsonDocument.Parse(vector);
        var record = Convert.FromHexString(document.RootElement.GetProperty("framingRecordHex").GetString()!);
        RecordHint inspected;
        try { inspected = ProtocolSession.InspectRecord(record, stream: false); }
        catch (ProtocolException error) { throw new InvalidDataException("Integration native ABI self-check failed", error); }
        if (inspected.Status != NativeStatus.Ok || inspected.Bytes != record.Length)
            throw new InvalidDataException("Integration native record self-check failed");
    }

    private static bool ResolveIntegrationNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(ProtocolSession).Assembly,
            (name, _, _) => name == "modi_protocol" ? NativeLibrary.Load(Path.Combine(AppContext.BaseDirectory, "modi_protocol.dll")) : IntPtr.Zero);
        return true;
    }
}
#endif
