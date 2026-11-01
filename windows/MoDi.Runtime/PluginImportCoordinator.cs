using System.Security.Cryptography;
using MoDi.App.Contracts;
using MoDi.App.Contracts.Plugins;
using MoDi.Plugin.Hosting;

namespace MoDi.Runtime;

/// <summary>One explicit review/confirmation path. No code executes during review, no trust from a manifest claim.
/// The trusted UI receives this port directly; it is not a general plugin service capability.</summary>
public sealed class PluginImportCoordinator(PluginInventoryStore store, PluginInstallationManager manager,
    Func<PreparedPluginPackage, PackageRiskReview> reviewer, TimeProvider? timeProvider = null, PluginSourceMetadataClient? sources = null)
    : IPluginImportCommands, IAsyncDisposable
{
    private readonly SemaphoreSlim _operation = new(1, 1);
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<Guid, Pending> _pending = [];
    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;
    private readonly object _stopGate = new();
    private Task? _stop;
    private int _closing;
    private long _pendingBytes;
    private readonly PluginSourceMetadataClient _sources = sources ?? new();
    public PluginFailure? LastDiagnostic { get; private set; }
    public event Action<PluginId?, PackageRiskReview>? ReviewChanged;

    public async Task<PluginImportReview> ReviewLocalPackageAsync(ReadOnlyMemory<byte> packageBytes, CancellationToken cancellationToken)
    {
        if (packageBytes.Length is 0 or > 134217728) throw new InvalidDataException("Plugin archive budget exceeded");
        ThrowIfClosing();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _operation.WaitAsync(linked.Token).ConfigureAwait(false);
        PackageRiskReview? notification = null;
        try
        {
            ThrowIfClosing(); RemoveExpired();
            RequireCapacity(packageBytes.Length);
            var captured = packageBytes.ToArray();
            return await Task.Run(() =>
            {
                linked.Token.ThrowIfCancellationRequested();
                var package = VerifiedPluginPackage.Read(captured, Convert.ToHexString(SHA256.HashData(captured)), "windows-managed");
                return Stage(package, PluginSource.Parse("local:import"), linked.Token, out notification);
            }, CancellationToken.None).ConfigureAwait(false);
        }
        finally { _operation.Release(); if (notification != null) Notify(null, notification); }
    }

    public Task<PluginImportReview> ReviewSourceAsync(string source, CancellationToken cancellationToken) =>
        ReviewSourceCoreAsync(source, null, CancellationToken.None, cancellationToken);
    /// <summary>Trusted owner control, not an SDK service. Nonce retains both the live predicate and
    /// owner's cancellation token, so a raw UI confirmation cannot bypass revocation of that owner.</summary>
    public Task<PluginImportReview> ReviewScopedSourceAsync(string source, Func<bool> isCurrent,
        CancellationToken ownerLifetime, CancellationToken cancellationToken) =>
        ReviewSourceCoreAsync(source, isCurrent ?? throw new ArgumentNullException(nameof(isCurrent)), ownerLifetime, cancellationToken);
    private async Task<PluginImportReview> ReviewSourceCoreAsync(string source, Func<bool>? isCurrent,
        CancellationToken ownerLifetime, CancellationToken cancellationToken)
    {
        var identity = PluginSource.Parse(source);
        if (identity.Kind == PluginSourceKind.LocalFile) throw new InvalidDataException("Use the explicit local byte import port");
        ThrowIfClosing();
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token, ownerLifetime);
        await _operation.WaitAsync(linked.Token).ConfigureAwait(false);
        PackageRiskReview? notification = null;
        try
        {
            ThrowIfClosing(); RemoveExpired(); RequireCapacity(1);
            if (isCurrent?.Invoke() == false) throw new ServiceAccessException(PluginFailureCode.Unavailable);
            var artifact = await _sources.ResolveAsync(identity, "windows-managed", linked.Token).ConfigureAwait(false);
            var package = await _sources.DownloadAsync(artifact, linked.Token, checked((int)(134217728 - _pendingBytes))).ConfigureAwait(false);
            return await Task.Run(() => Stage(package, identity, linked.Token, out notification, isCurrent, ownerLifetime), CancellationToken.None).ConfigureAwait(false);
        }
        finally { _operation.Release(); if (notification != null) Notify(null, notification); }
    }
    private PluginImportReview Stage(VerifiedPluginPackage package, PluginSource source, CancellationToken token, out PackageRiskReview? review,
        Func<bool>? isCurrent = null, CancellationToken ownerLifetime = default)
    {
        RequireCapacity(package.ArchiveSize); token.ThrowIfCancellationRequested();
        var prepared = store.Prepare(package, source);
        review = reviewer(prepared); review.RequireBoundTo(package.Sha256); token.ThrowIfCancellationRequested();
        if (isCurrent?.Invoke() == false) throw new ServiceAccessException(PluginFailureCode.Unavailable);
        var id = Guid.NewGuid(); var manifest = package.Declaration.Manifest;
        var result = new PluginImportReview(id, manifest.Id.Value, manifest.Version, manifest.Publisher,
            source.Identity, package.Sha256, Safety(review), manifest.RequestedPermissions, manifest.Roles.Contains(PluginRole.Transport));
        _pending.Add(id, new(prepared, review, _clock.GetTimestamp(), package.ArchiveSize, isCurrent, ownerLifetime)); _pendingBytes += package.ArchiveSize;
        return result;
    }
    private void RequireCapacity(int size)
    {
        if (_pending.Count >= 4 || _pendingBytes + size > 134217728) throw new InvalidOperationException("Complete or cancel a pending review first");
    }

    public async Task<OperationResult> ConfirmInstallAsync(Guid requestId, bool accepted, CancellationToken cancellationToken)
    {
        if (Volatile.Read(ref _closing) != 0) return OperationResult.Failure("PLUGIN_IMPORT_CLOSED", "插件管理正在关闭");
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _lifetime.Token);
        await _operation.WaitAsync(linked.Token).ConfigureAwait(false);
        (PluginId Id, PackageRiskReview Review)? notification = null;
        try
        {
            ThrowIfClosing(); RemoveExpired();
            if (!_pending.Remove(requestId, out var pending)) return OperationResult.Failure("PLUGIN_REVIEW_EXPIRED", "请重新检查插件后再确认");
            _pendingBytes -= pending.Size;
            if (!accepted) return OperationResult.Success("已取消，未运行插件");
            if (pending.OwnerLifetime.IsCancellationRequested || pending.IsCurrent?.Invoke() == false)
                return OperationResult.Failure("PLUGIN_REVIEW_SCOPE_REVOKED", "请求所属会话已失效，请重新发起");
            using var execution = CancellationTokenSource.CreateLinkedTokenSource(linked.Token, pending.OwnerLifetime);
            var approval = PackageRiskApproval.Acknowledge(pending.Review);
            var current = reviewer(pending.Package); approval.RequireBoundTo(current);
            if (pending.IsCurrent?.Invoke() == false) return OperationResult.Failure("PLUGIN_REVIEW_SCOPE_REVOKED", "请求所属会话已失效");
            var result = await manager.InstallAsync(pending.Package.Package, pending.Package.Source, current, execution.Token, approval).ConfigureAwait(false);
            notification = (result.Id, current);
            return OperationResult.Success(result.PendingRestart ? "重启后生效" : "已安装");
        }
        catch (Exception error)
        {
            LastDiagnostic = new(PluginFailureCode.InternalFailure, "plugin-import:" + error.GetType().Name + ":0x" + error.HResult.ToString("X8"));
            return OperationResult.Failure("PLUGIN_IMPORT_REJECTED", "插件未能完成安装，请检查审查、依赖和恢复状态");
        }
        finally { _operation.Release(); if (notification is { } installed) Notify(installed.Id, installed.Review); }
    }

    private void RemoveExpired()
    {
        foreach (var id in _pending.Where(item => _clock.GetElapsedTime(item.Value.Created) >= TimeSpan.FromMinutes(10)).Select(item => item.Key).ToArray())
        { _pendingBytes -= _pending[id].Size; _pending.Remove(id); }
    }
    private void ThrowIfClosing()
    { if (Volatile.Read(ref _closing) != 0) throw new ServiceAccessException(PluginFailureCode.Unavailable); }
    private void Notify(PluginId? id, PackageRiskReview review)
    {
        foreach (var subscriber in ReviewChanged?.GetInvocationList() ?? [])
            try { ((Action<PluginId?, PackageRiskReview>)subscriber)(id, review); }
            catch (Exception error) { LastDiagnostic = new(PluginFailureCode.InternalFailure, "review-observer:" + error.GetType().Name); }
    }
    private static PluginSafetySnapshot Safety(PackageRiskReview review) => new(
        Enum.Parse<PluginRiskReviewStatus>(review.Status.ToString()), review.Coverage, review.RuleVersion,
        review.Findings, PluginIsolationSupport.Unverified, PluginIsolationSupport.Unverified, PluginIsolationSupport.NotProvided);
    public ValueTask DisposeAsync()
    {
        Task cleanup;
        lock (_stopGate) { Volatile.Write(ref _closing, 1); cleanup = _stop ??= StopCoreAsync(); }
        return new(cleanup);
    }
    private async Task StopCoreAsync()
    {
        await _lifetime.CancelAsync().ConfigureAwait(false);
        await _operation.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try { _pending.Clear(); _pendingBytes = 0; }
        finally { _operation.Release(); }
        if (sources == null) _sources.Dispose();
        // Keep the CTS allocated: racing rejected calls can inspect a canceled token, never disposed state.
    }
    private sealed record Pending(PreparedPluginPackage Package, PackageRiskReview Review, long Created, int Size,
        Func<bool>? IsCurrent = null, CancellationToken OwnerLifetime = default);
}
