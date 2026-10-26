using MoDi.App.Contracts.Plugins;
using MoDi.Probe.Private;

namespace MoDi.Probe.Local;

// Self-authored external fixture only. Never registered in the shipping application.
public sealed class ProbePlugin : IPlugin, IBusinessPlugin
{
    private readonly List<ProbeInstance> _instances = [];
    private bool _initialized;
    private IServiceLease<IProgress<string>>? _events;
    public string DependencyIdentity => ProbeMessage.Identity;
    public bool FailRelease { get; set; }

    public async Task InitializeAsync(IPluginContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _events = await context.Services.AcquireAsync<IProgress<string>>(CapabilityId.Parse("test.events"), cancellationToken);
        _events.Service.Report("initialized");
        _initialized = true;
    }

    public IBusinessInstance CreateInstance(IBusinessContext context)
    {
        if (!_initialized) throw new InvalidOperationException("Plugin is not initialized");
        var instance = new ProbeInstance(context.Request);
        _instances.Add(instance);
        return instance;
    }

    public async Task ReleaseAsync(CancellationToken cancellationToken)
    {
        if (FailRelease) throw new InvalidOperationException("Injected fixture cleanup failure");
        foreach (var instance in _instances) await instance.StopAsync(cancellationToken);
        _instances.Clear();
        if (_events != null) { await _events.DisposeAsync(); _events = null; }
        _initialized = false;
    }

    private sealed class ProbeInstance(BusinessInstanceRequest request) : IBusinessInstance
    {
        private CancellationTokenSource? _ownedCancellation;
        private Task? _ownedTask;
        public BusinessInstanceSnapshot Snapshot { get; private set; } = new(
            request.Id, request.Scope, request.Generation, BusinessInstanceState.Created);
        public Task StartAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_ownedTask != null) throw new InvalidOperationException("Already started");
            _ownedCancellation = new CancellationTokenSource();
            _ownedTask = RunAsync(_ownedCancellation.Token);
            Snapshot = Snapshot with { State = BusinessInstanceState.Running };
            return Task.CompletedTask;
        }
        public async Task StopAsync(CancellationToken cancellationToken)
        {
            if (_ownedTask != null)
            {
                _ownedCancellation!.Cancel();
                await _ownedTask.WaitAsync(cancellationToken);
                _ownedTask = null;
                _ownedCancellation.Dispose();
                _ownedCancellation = null;
            }
            Snapshot = Snapshot with { State = BusinessInstanceState.Stopped };
        }
        private static async Task RunAsync(CancellationToken cancellationToken)
        {
            try { await Task.Delay(Timeout.Infinite, cancellationToken); }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        }
    }
}
