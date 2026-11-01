using MoDi.App.Contracts;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;

namespace MoDi.Runtime;

/// <summary>Picker/source choice and review are owned by the trusted platform host, never package claims.</summary>
public sealed record PluginImportRequest(VerifiedPluginPackage Package, PluginSource Source, PackageRiskReview Review,
    PackageRiskApproval? Approval = null);

/// <summary>Trusted host adapter for the catalog contract. Native composition owns its subscription and shutdown;
/// application UI adoption is a separate takeover slice. Package claims cannot acquire this control service.</summary>
public sealed class RuntimePluginCatalogService(PluginRuntimeHost host, PluginInventoryStore store, PluginInstallationManager manager,
    Func<CancellationToken, Task<PluginImportRequest?>> choosePackage) : IPluginCatalogService, IDisposable, IAsyncDisposable
{
    private readonly object _reviewGate = new();
    private readonly Dictionary<PluginId, PackageRiskReview> _reviews = [];
    private readonly Dictionary<PluginId, string> _restoreFailures = [];
    private PluginSafetySnapshot? _lastImportReview;
    private int _attached;
    private int _closing;
    private readonly SemaphoreSlim _operations = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    public void AttachHostNotifications()
    { if (Interlocked.Exchange(ref _attached, 1) == 0) host.SnapshotChanged += Publish; }
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _closing, 1) == 0) _lifetime.Cancel();
        if (Interlocked.Exchange(ref _attached, 0) != 0) host.SnapshotChanged -= Publish;
    }
    public async ValueTask DisposeAsync()
    {
        Dispose();
        await _operations.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        _operations.Release(); // Running control transactions have drained; no new transaction is admitted.
    }
    private async Task<OperationResult> Run(Func<CancellationToken, Task<OperationResult>> operation, CancellationToken token)
    {
        if (Volatile.Read(ref _closing) != 0) return OperationResult.Failure("PLUGIN_MANAGEMENT_CLOSED", "插件管理正在关闭");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, _lifetime.Token);
        try { await _operations.WaitAsync(linked.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) { return OperationResult.Failure("PLUGIN_MANAGEMENT_CANCELLED", "操作已取消"); }
        try
        {
            if (Volatile.Read(ref _closing) != 0) return OperationResult.Failure("PLUGIN_MANAGEMENT_CLOSED", "插件管理正在关闭");
            return await operation(linked.Token).ConfigureAwait(false);
        }
        finally { _operations.Release(); }
    }
    public void RecordReview(PluginId? id, PackageRiskReview review)
    {
        lock (_reviewGate)
        {
            _lastImportReview = DescribeReview(review, false);
            if (id is { } installed) { _reviews[installed] = review; _restoreFailures.Remove(installed); }
        }
        Publish();
    }
    public void RecordRestoreFailure(PluginId id, string code)
    { lock (_reviewGate) _restoreFailures[id] = code; Publish(); }
    public event Action<PluginCatalogSnapshot>? SnapshotChanged;
    public PluginFailure? LastDiagnostic { get; private set; }
    public PluginCatalogSnapshot Snapshot
    {
        get
        {
            var states = host.Snapshots.ToDictionary(item => item.Id);
            var declarations = host.Declarations.ToDictionary(item => item.Id);
            IReadOnlyList<PluginId> selectedIds;
            var inventoryReadable = true;
            try { selectedIds = store.SelectionIds(); }
            catch (Exception error) when (error is IOException or InvalidDataException) { selectedIds = []; inventoryReadable = false; }
            var ids = selectedIds.Concat(states.Keys).Distinct().OrderBy(id => id.Value, StringComparer.Ordinal);
            var entries = new List<PluginEntrySnapshot>();
            foreach (var id in ids)
            {
                states.TryGetValue(id, out var state); declarations.TryGetValue(id, out var manifest);
                try
                {
                    var selection = state?.Protected == true ? null : store.ReadSelection(id);
                    var enabled = state?.State == PluginRuntimeState.Initialized;
                    var isCore = state?.Protected == true;
                    var health = state?.State switch
                    {
                        PluginRuntimeState.InitializeFailed or PluginRuntimeState.ReleaseFailed => PluginHealth.Crashed,
                        PluginRuntimeState.Initializing or PluginRuntimeState.Releasing => PluginHealth.Loading,
                        PluginRuntimeState.Initialized => isCore ? PluginHealth.BuiltIn : PluginHealth.Healthy,
                        _ => PluginHealth.Disabled,
                    };
                    var operation = isCore ? null : store.ReadOperation(id);
                    var detail = operation?.Stage is PluginInstallStage.PendingRestart or PluginInstallStage.RemovalPendingRestart
                        ? "更改将在重启后生效" : state?.Failure?.Diagnostic ?? (enabled ? "已启用" : "未运行");
                    string? recovery;
                    lock (_reviewGate) _restoreFailures.TryGetValue(id, out recovery);
                    if (!isCore && recovery != null && !enabled) { health = PluginHealth.Incompatible; detail = "需要重新审查或恢复：" + recovery; }
                    entries.Add(new(id.Value, id.Value, isCore, enabled, !isCore, health, detail,
                        new(selection?.Version ?? manifest?.Version ?? "unknown", selection?.Publisher ?? manifest?.Publisher ?? "unknown",
                            manifest?.ProvidedCapabilities.Select(capability => capability.Value).ToArray() ?? []),
                        SafetyFor(id, selection?.PackageSha256),
                        !isCore && manifest?.Roles.Contains(PluginRole.Transport) != true &&
                            state?.State is PluginRuntimeState.Registered or PluginRuntimeState.Released or PluginRuntimeState.Initialized));
                }
                catch (Exception error) when (error is IOException or InvalidDataException)
                {
                    entries.Add(new(id.Value, id.Value, state?.Protected == true, false, false, PluginHealth.Incompatible,
                        "插件记录需要检查；其他插件不受此记录影响", new("unknown", "unknown", []), CanToggle: false));
                }
            }
            lock (_reviewGate)
                return new(Array.AsReadOnly(entries.ToArray()), inventoryReadable,
                    inventoryReadable ? "风险检查仅覆盖所列项目，不代表安全沙箱" : "插件清单需要检查；已加载插件状态仍可读取", _lastImportReview);
        }
    }
    public Task<OperationResult> ImportAsync(CancellationToken cancellationToken) => Run(ImportCoreAsync, cancellationToken);
    private async Task<OperationResult> ImportCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            var request = await choosePackage(cancellationToken).ConfigureAwait(false);
            if (request == null) return OperationResult.Success("已取消");
            request.Review.RequireBoundTo(request.Package.Sha256);
            lock (_reviewGate) { _lastImportReview = DescribeReview(request.Review, false); }
            Publish(); // Show rejected/incomplete evidence as an attempted import, never as selected-package evidence.
            var result = await manager.InstallAsync(request.Package, request.Source, request.Review, cancellationToken, request.Approval).ConfigureAwait(false);
            lock (_reviewGate) { _reviews[result.Id] = request.Review; }
            Publish(); return OperationResult.Success(result.PendingRestart ? "重启后生效" : "已安装");
        }
        catch (Exception error)
        { return Failed("PLUGIN_IMPORT_FAILED", "插件尚未安装完成，请查看检查结果与恢复状态", error); }
    }
    private PluginSafetySnapshot? SafetyFor(PluginId id, string? selectedHash)
    {
        PackageRiskReview? review;
        lock (_reviewGate) { _reviews.TryGetValue(id, out review); }
        if (review == null || !string.Equals(review.PackageSha256, selectedHash, StringComparison.OrdinalIgnoreCase)) return null;
        return DescribeReview(review, true);
    }
    private static PluginSafetySnapshot DescribeReview(PackageRiskReview review, bool installed) => new(
        review.Status switch {
            PackageRiskStatus.NotReviewed => PluginRiskReviewStatus.NotReviewed,
            PackageRiskStatus.NoKnownRisk => PluginRiskReviewStatus.NoKnownRisk,
            PackageRiskStatus.RiskDetected => PluginRiskReviewStatus.RiskDetected,
            PackageRiskStatus.Rejected => PluginRiskReviewStatus.Rejected,
            PackageRiskStatus.Incomplete => PluginRiskReviewStatus.Incomplete,
            _ => PluginRiskReviewStatus.Unavailable,
        }, review.Coverage, review.RuleVersion, Array.AsReadOnly(review.Findings.ToArray()),
        installed ? PluginIsolationSupport.Supported : PluginIsolationSupport.Unverified,
        installed ? PluginIsolationSupport.Supported : PluginIsolationSupport.Unverified,
        PluginIsolationSupport.NotProvided);
    public Task<OperationResult> SetEnabledAsync(string id, bool enabled, CancellationToken cancellationToken) =>
        Run(token => SetEnabledCoreAsync(id, enabled, token), cancellationToken);
    private async Task<OperationResult> SetEnabledCoreAsync(string id, bool enabled, CancellationToken cancellationToken)
    {
        if (!PluginId.TryParse(id, out var parsed) || host.Snapshots.Any(state => state.Id == parsed && state.Protected))
            return OperationResult.Failure("PLUGIN_PROTECTED", "核心插件不能禁用或替换");
        try
        {
            var selection = store.ReadSelection(parsed);
            if (host.Declarations.Any(item => item.Id == parsed && item.Roles.Contains(PluginRole.Transport)) ||
                (selection != null && store.ReadSelectedPackage(parsed)?.Package.Declaration.Manifest.Roles.Contains(PluginRole.Transport) == true))
                return OperationResult.Failure("PLUGIN_RESTART_REQUIRED", "传输插件的更改只能在重启后生效，不能热启停");
            if (!enabled && selection != null) store.SetDesiredEnabled(parsed, selection.PackageSha256, false); // Persist stop intent before stopping.
            if (enabled) await host.ActivateExternalAsync(parsed).WaitAsync(cancellationToken).ConfigureAwait(false);
            else await host.DeactivateExternalAsync(parsed, cancellationToken).ConfigureAwait(false);
            if (enabled && selection != null) store.SetDesiredEnabled(parsed, selection.PackageSha256, true);
            Publish(); return OperationResult.Success();
        }
        catch (Exception error)
        { return Failed("PLUGIN_LIFECYCLE_REJECTED", "操作未完成；请检查依赖、重启要求或资源恢复状态", error); }
    }
    public Task<OperationResult> UninstallAsync(string id, CancellationToken cancellationToken) =>
        Run(token => UninstallCoreAsync(id, token), cancellationToken);
    private async Task<OperationResult> UninstallCoreAsync(string id, CancellationToken cancellationToken)
    {
        if (!PluginId.TryParse(id, out var parsed)) return OperationResult.Failure("PLUGIN_ID_INVALID", "插件标识无效");
        try { await manager.UninstallAsync(parsed, cancellationToken).ConfigureAwait(false); Publish(); return OperationResult.Success("移除请求已完成，数据仍保留；传输插件需重启生效"); }
        catch (Exception error)
        { return Failed("PLUGIN_UNINSTALL_FAILED", "未能移除；核心保护、依赖或资源状态需要检查", error); }
    }
    private OperationResult Failed(string code, string message, Exception error)
    {
        LastDiagnostic = new(PluginFailureCode.InternalFailure, code + ":" + error.GetType().Name + ":0x" + error.HResult.ToString("X8"));
        Publish();
        return OperationResult.Failure(code, message);
    }
    private void Publish()
    {
        if (Volatile.Read(ref _closing) != 0) return;
        try
        {
            var snapshot = Snapshot;
            if (Volatile.Read(ref _closing) != 0) return;
            foreach (var subscriber in SnapshotChanged?.GetInvocationList() ?? [])
            {
                try { ((Action<PluginCatalogSnapshot>)subscriber)(snapshot); }
                catch (Exception error) { LastDiagnostic = new(PluginFailureCode.InternalFailure, "catalog-observer:" + error.GetType().Name); }
            }
        }
        catch (Exception error) { LastDiagnostic = new(PluginFailureCode.InternalFailure, "catalog-snapshot:" + error.GetType().Name); }
        // Notification/diagnostic failures cannot roll back or misreport a completed lifecycle transaction.
    }
}
