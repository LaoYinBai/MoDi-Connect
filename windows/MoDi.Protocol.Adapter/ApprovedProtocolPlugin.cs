using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Protocol.Adapter;

/// <summary>Approved binary consumer only. The current artifact has no approved NextCore authentication,
/// Session/Channel or companion API. No legacy HELLO fallback or application-private wire is created.</summary>
public sealed partial class ApprovedProtocolPlugin : IPlugin, IServicePlugin, IProtocolStatus, IProtocolControl, IProtocolPairingControl, IProtocolAdmissionControl
{
    private readonly object _gate = new();
    private ProtocolAvailability _artifact = new("", "", "", [],
        new(PluginFailureCode.Unavailable, "PROTOCOL_PLUGIN_NOT_ACTIVE"));
    private bool _active;
    private PluginInstanceId _instance;
    public static PluginManifest Declaration => new() {
        Id = PluginId.Parse("core.protocol"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.8",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(CapabilityId.Parse("protocol.status"), "0.1.0")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var artifact = LoadArtifact();
        cancellationToken.ThrowIfCancellationRequested();
        lock (_gate) { _artifact = artifact; _instance = context.InstanceId; _active = true; }
        return Task.CompletedTask;
    }

    private static ProtocolAvailability LoadArtifact()
    {
        var expected = new ProtocolAvailability("", "", "", []);
        try
        {
            using var input = typeof(ApprovedProtocolPlugin).Assembly.GetManifestResourceStream("approved-protocol.json")
                ?? throw new InvalidDataException("Missing approved artifact metadata");
            using var document = JsonDocument.Parse(input);
            var root = document.RootElement;
#if MODI_PROTOCOL_INTEGRATION
            expected = new(root.GetProperty("artifactVersion").GetString() ?? "",
                root.GetProperty("sourceCommit").GetString() ?? "",
                CandidateDigest(root, "lifecycle.json"), []);
            VerifyIntegrationArtifact(root, expected);
            return expected with
            {
                SupportedFeatures = Array.AsReadOnly(new[] { new ProvidedService(CapabilityId.Parse("protocol.native-abi1"), "0.1.0") }),
                Failure = new(PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION"),
            };
#else
            expected = new(root.GetProperty("protocolVersion").GetString() ?? "",
                root.GetProperty("sourceCommit").GetString() ?? "",
                root.GetProperty("vectorSet").GetProperty("sha256").GetString() ?? "", []);
            VerifyCodec(expected);
            return expected with
            {
                SupportedFeatures = Array.AsReadOnly(new[] { new ProvidedService(CapabilityId.Parse("protocol.legacy-codec"), "0.1.0") }),
                Failure = new(PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_MISSING_NEXTCORE_SESSION"),
            };
#endif
        }
        catch (Exception error) when (error is IOException or InvalidDataException or BadImageFormatException or
            TypeLoadException or MissingMemberException or TypeInitializationException or JsonException or
            KeyNotFoundException or InvalidOperationException or ArgumentException
#if MODI_PROTOCOL_INTEGRATION
            or DllNotFoundException or FormatException
#endif
            )
        {
            return expected with { Failure = new(PluginFailureCode.Incompatible, "APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED") };
        }
    }

    // Dependency resolution can fail when the JIT enters the codec method.
#if !MODI_PROTOCOL_INTEGRATION
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void VerifyCodec(ProtocolAvailability expected)
    {
        if (expected.ArtifactVersion != "0.1.1") throw new InvalidDataException("No approved binary consumer profile for this artifact");
        var binary = typeof(PacketHeaderCodec).Assembly;
        var metadata = binary.GetCustomAttributes<AssemblyMetadataAttribute>().ToDictionary(item => item.Key, item => item.Value);
        if (binary.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion != expected.ArtifactVersion ||
            metadata.GetValueOrDefault("MoDiProtocolCommit") != expected.SourceCommit ||
            metadata.GetValueOrDefault("MoDiProtocolVectorSha256") != expected.VectorSha256)
            throw new InvalidDataException("Loaded protocol binary differs from approved metadata");
        var codec = new PacketHeaderCodec();
        var packet = new Packet { Type = PacketType.Data, LinkType = LinkType.WifiLan, Sequence = 7, Payload = [1, 2, 3] };
        var decoded = codec.Decode(codec.Encode(packet));
        if (decoded is not { } actual || actual.Type != packet.Type || actual.Sequence != packet.Sequence || !actual.Payload.AsSpan().SequenceEqual(packet.Payload.AsSpan()))
            throw new InvalidDataException("Approved codec self-check failed");
    }
#endif
    public ProtocolAvailability GetSnapshot() { lock (_gate) return _active ? _artifact : _artifact with {
        SupportedFeatures = [], Failure = new(PluginFailureCode.Unavailable, "PROTOCOL_PLUGIN_NOT_ACTIVE") }; }
    public void RegisterServices(IServicePublisher publisher) => publisher.Publish<IProtocolStatus>(CapabilityId.Parse("protocol.status"), _ => this);
    public bool IsCurrentAuthenticated(ProtocolSessionBinding binding) => false; // This approved profile cannot create authenticated sessions.
    public Task<IProtocolSessionLease> OpenSessionAsync(ProtocolSessionBinding binding, IProtocolConnectionUsage usage, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested(); ArgumentNullException.ThrowIfNull(binding); ArgumentNullException.ThrowIfNull(usage);
        if (binding != usage.Binding || !usage.IsActive || binding.LocalPeer == binding.ExpectedPeer ||
            !App.Contracts.Connectivity.PeerId.TryParse(binding.LocalPeer.Value, out _) ||
            !App.Contracts.Connectivity.PeerId.TryParse(binding.ExpectedPeer.Value, out _) ||
            !App.Contracts.Connectivity.SessionId.TryParse(binding.SessionId.Value, out _) ||
            binding.ConnectionId.Value == Guid.Empty || binding.ConnectionGeneration.Value <= 0)
            return Task.FromException<IProtocolSessionLease>(new ArgumentException("Protocol target/use binding is invalid or stale"));
        lock (_gate)
        {
            if (!_active) return Task.FromException<IProtocolSessionLease>(new ProtocolCapabilityUnavailableException("PROTOCOL_PLUGIN_NOT_ACTIVE"));
            if (usage.OwnerId != _instance) return Task.FromException<IProtocolSessionLease>(new ArgumentException("Byte usage belongs to another plugin load"));
            return Task.FromException<IProtocolSessionLease>(new ProtocolCapabilityUnavailableException(_artifact.Failure!.Diagnostic));
        }
    }
    public Task<ProtocolInvitationDocument> CreateInvitationAsync(App.Contracts.Connectivity.PeerId localPeer,
        IReadOnlyList<ProtocolInvitationEndpoint> endpoints, DateTimeOffset expiresAt, IResourceScope resources, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return Task.FromException<ProtocolInvitationDocument>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS")); }
    public Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken token)
        => Task.FromException<IProtocolAdmissionLease>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION"));
    public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token)
    { token.ThrowIfCancellationRequested(); return Task.FromException<ProtocolInvitationTarget>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS")); }
    public Task ReleaseAsync(CancellationToken cancellationToken) { lock (_gate) _active = false; return Task.CompletedTask; }
}
