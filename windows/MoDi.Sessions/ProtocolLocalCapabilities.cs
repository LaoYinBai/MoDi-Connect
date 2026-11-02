using MoDi.App.Contracts.Plugins;
using MoDi.App.Contracts.Protocols;

namespace MoDi.Sessions;

public sealed partial class ProtocolSessionOwner
{
    private IOwnedWork? _capabilityPublication;
    private bool _capabilityPublicationStarted;
    private Task? _capabilityOpening;
    /// <summary>Native product authentication callback. Initial publication is awaited before business use;
    /// subsequent changes are Session-owned and throttled. No mutation of Host/registry by the protocol.</summary>
    public Task PublishLocalCapabilitiesAsync(Func<IReadOnlyList<ProvidedService>> read,
        IResourceScope resources, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(read);
        IProtocolLocalCapabilities profile; ProtocolSessionBinding binding;
        lock (_gate) {
            var snapshot = GetSnapshot();
            if (_capabilityPublicationStarted || snapshot.Phase != ProtocolSessionPhase.Authenticated ||
                _lease is not IProtocolLocalCapabilities found || found.Binding != snapshot.Binding)
                throw new ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_LOCAL_CAPABILITY_PROFILE");
            _capabilityPublicationStarted = true; profile = found; binding = snapshot.Binding;
            return _capabilityOpening = Task.Run(() => PublishCoreAsync(read, resources, profile, binding, token));
        }
    }
    private async Task PublishCoreAsync(Func<IReadOnlyList<ProvidedService>> read, IResourceScope resources,
        IProtocolLocalCapabilities profile, ProtocolSessionBinding binding, CancellationToken token)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        var current = Capture(read);
        await profile.UpdateLocalCapabilitiesAsync(current, linked.Token).ConfigureAwait(false);
        linked.Token.ThrowIfCancellationRequested();
        lock (_gate) {
            if (_closing || _closed || GetSnapshot().Phase != ProtocolSessionPhase.Authenticated) throw new InvalidOperationException("Session ended during capability publication");
            _capabilityPublication = resources.Run(async owned => {
                using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(owned, _lifetime.Token);
                try {
                    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
                    while (await timer.WaitForNextTickAsync(lifetime.Token).ConfigureAwait(false)) {
                        if (GetSnapshot().Phase != ProtocolSessionPhase.Authenticated || profile.Binding != binding) throw new InvalidDataException("Capability authority revoked");
                        var next = Capture(read);
                        if (next.SequenceEqual(current)) continue;
                        await profile.UpdateLocalCapabilitiesAsync(next, lifetime.Token).ConfigureAwait(false); current = next;
                    }
                } catch (OperationCanceledException) when (lifetime.IsCancellationRequested) { }
                catch (Exception error) {
                    lock (_gate) _failure = new(PluginFailureCode.Unavailable, "local-capabilities:" + error.GetType().Name);
                    _ = CloseAsync(default); // Do not join this publication task from itself.
                }
            });
        }
    }
    private static IReadOnlyList<ProvidedService> Capture(Func<IReadOnlyList<ProvidedService>> read)
    {
        var items = read().Take(513).ToArray();
        if (items.Length > 512 || items.Select(item => item.CapabilityId).Distinct().Count() != items.Length ||
            items.Any(item => !CapabilityId.TryParse(item.CapabilityId.Value, out _) || string.IsNullOrWhiteSpace(item.ContractVersion)))
            throw new InvalidDataException("Invalid local capability publication");
        return Array.AsReadOnly(items.OrderBy(item => item.CapabilityId.Value, StringComparer.Ordinal).ToArray());
    }
}
