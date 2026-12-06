using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using MoDi.App.Contracts.Connectivity;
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
    private readonly PeerId? _localPeer;
    private readonly ProtocolInvitationIssuer? _invitationIssuer;

    private readonly Func<DateTimeOffset> _wallClock = () => DateTimeOffset.UtcNow;

    public ApprovedProtocolPlugin() { }

    public ApprovedProtocolPlugin(PeerId localPeer, Func<byte[]> readPublicKey, Func<DateTimeOffset>? wallClock = null)
    {
        ArgumentNullException.ThrowIfNull(readPublicKey);
        _localPeer = localPeer;
        _wallClock = wallClock ?? (() => DateTimeOffset.UtcNow);
        _invitationIssuer = new(localPeer, readPublicKey, _wallClock);
    }
    private readonly IProtocolAdmissionAuthority? _admissionAuthority;
    private readonly Func<ulong>? _monotonicClock;
    private readonly Func<IReadOnlyList<MoDi.App.Contracts.Transports.TransportProviderDescriptor>>? _transportProviders;

    public ApprovedProtocolPlugin(PeerId localPeer, IProtocolAdmissionAuthority admissionAuthority, Func<ulong> monotonicClock,
        Func<DateTimeOffset>? wallClock = null,
        Func<IReadOnlyList<MoDi.App.Contracts.Transports.TransportProviderDescriptor>>? transportProviders = null)
        : this(localPeer, admissionAuthority.ReadPublicKey, wallClock)
    {
        _admissionAuthority = admissionAuthority;
        _monotonicClock = monotonicClock ?? throw new ArgumentNullException(nameof(monotonicClock));
        _transportProviders = transportProviders;
    }

    public sealed record IdentityCrypto(
        Func<byte[], byte[]> PublicKey,
        Func<byte[], byte[]> InitialPeerId,
        Func<byte[], ReadOnlyMemory<byte>, byte[]> Sign);

    public static bool IsIntegrationBuild =>
#if MODI_PROTOCOL_INTEGRATION
        true;
#else
        false;
#endif

    public static IdentityCrypto GetIntegrationIdentityCrypto()
    {
#if MODI_PROTOCOL_INTEGRATION
        return LoadArtifact().SupportedFeatures.Any(feature => feature.CapabilityId.Value == "protocol.native-abi1")
            ? CreateIdentityCrypto()
            : throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_ARTIFACT_LOAD_FAILED");
#else
        throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION");
#endif
    }

    public static PluginManifest Declaration => new() {
        Id = PluginId.Parse("core.protocol"), Publisher = "modi.core", Version = "0.1.0", ApiRange = "^0.1.8",
        Roles = [PluginRole.CoreService], ProvidedServices = [new(CapabilityId.Parse("protocol.status"), "0.1.0")],
    };
    public Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var artifact = LoadArtifact();
#if MODI_PROTOCOL_INTEGRATION
        if (_admissionAuthority is not null &&
            artifact.SupportedFeatures.Any(feature => feature.CapabilityId.Value == "protocol.native-abi1"))
        {
            artifact = artifact with
            {
                SupportedFeatures = Array.AsReadOnly(artifact.SupportedFeatures.Concat([
                    new ProvidedService(CapabilityId.Parse("protocol.invitations"), "0.1.0"),
                    new ProvidedService(CapabilityId.Parse("protocol.qr-admission"), "0.1.0"),
                    new ProvidedService(CapabilityId.Parse("protocol.admission"), "0.1.0"),
                    new ProvidedService(CapabilityId.Parse("protocol.sessions"), "0.1.0"),
                ]).ToArray()),
                Failure = null,
            };
        }
#endif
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
                SupportedFeatures = Array.AsReadOnly(new[] {
                    new ProvidedService(CapabilityId.Parse("protocol.native-abi1"), "0.1.0"),
                    new ProvidedService(CapabilityId.Parse("protocol.invitation-preview"), "0.1.0"),
                }),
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
    public bool IsCurrentAuthenticated(ProtocolSessionBinding binding)
    {
#if MODI_PROTOCOL_INTEGRATION
        lock (_gate)
            return _active && _sessions.Any(session => session.IsCurrent(binding));
#else
        return false;
#endif
    }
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
            return Task.FromException<IProtocolSessionLease>(new ProtocolCapabilityUnavailableException(_artifact.Failure?.Diagnostic ?? "APPROVED_PROTOCOL_MISSING_DIRECT_SESSION"));
        }
    }
    public Task<ProtocolInvitationDocument> CreateInvitationAsync(PeerId localPeer,
        IReadOnlyList<ProtocolInvitationEndpoint> endpoints, DateTimeOffset expiresAt, IResourceScope resources, CancellationToken token) =>
        CreateInvitationAsync(localPeer, endpoints, expiresAt, ProtocolAuthorizationMode.LongTerm, resources, token);

    public Task<ProtocolInvitationDocument> CreateInvitationAsync(PeerId localPeer,
        IReadOnlyList<ProtocolInvitationEndpoint> endpoints, DateTimeOffset expiresAt, ProtocolAuthorizationMode mode,
        IResourceScope resources, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        lock (_gate)
        {
            if (!_active || _invitationIssuer is null ||
                !_artifact.SupportedFeatures.Any(feature => feature.CapabilityId.Value == "protocol.invitation-preview"))
                return Task.FromException<ProtocolInvitationDocument>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS"));
            if (_localPeer != localPeer) return Task.FromException<ProtocolInvitationDocument>(
                new ArgumentException("Invitation requires the owned local identity", nameof(localPeer)));
            return Task.FromResult(_invitationIssuer.Issue(endpoints, expiresAt, resources, mode));
        }
    }
    public Task<IProtocolAdmissionLease> AdmitAsync(ProtocolAdmissionBinding binding, IProtocolAdmissionUsage usage, CancellationToken token)
    {
#if MODI_PROTOCOL_INTEGRATION
        return AdmitIntegrationAsync(binding, usage, token);
#else
        return Task.FromException<IProtocolAdmissionLease>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION"));
#endif
    }
    public Task<ProtocolInvitationTarget> ReadInvitationAsync(string presentation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
#if MODI_PROTOCOL_INTEGRATION
        lock (_gate)
        {
            if (_active && _artifact.SupportedFeatures.Any(feature => feature.CapabilityId.Value == "protocol.invitation-preview"))
                return Task.FromResult(PreviewIntegrationInvitation(presentation, _wallClock()));
        }
#endif
        return Task.FromException<ProtocolInvitationTarget>(new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_INVITATIONS"));
    }
    public Task ReleaseAsync(CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            _active = false;
            _invitationIssuer?.RevokeAll();
#if MODI_PROTOCOL_INTEGRATION
            if (_sessionCleanup is null)
            {
                var sessions = _sessions.ToArray();
                _sessionCleanup = Task.Run(() => CloseIntegrationSessionsAsync(sessions));
            }
            return _sessionCleanup.WaitAsync(cancellationToken);
#else
            return Task.CompletedTask;
#endif
        }
    }
}
