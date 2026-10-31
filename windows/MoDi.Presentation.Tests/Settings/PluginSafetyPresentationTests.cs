using MoDi.App.Contracts;
using MoDi.Presentation.Settings;
using MoDi.Presentation.Tests.TestDoubles;

namespace MoDi.Presentation.Tests.Settings;

public sealed class PluginSafetyPresentationTests
{
    [Fact]
    public async Task Core_toggle_is_disabled_and_backend_snapshots_return_to_the_UI_context()
    {
        var saved = SynchronizationContext.Current;
        var context = new QueuedContext();
        PluginManagerCardViewModel vm;
        var core = new PluginEntrySnapshot("core.example", "Core", true, true, false, PluginHealth.BuiltIn,
            "不可禁用", new("0.1.0", "modi.core", []), CanToggle: false);
        var catalog = new RecordingPluginCatalogService(new([core], false, "host"));
        try { SynchronizationContext.SetSynchronizationContext(context); vm = new(catalog); }
        finally { SynchronizationContext.SetSynchronizationContext(saved); }
        using (vm)
        {
            var entry = Assert.Single(vm.Entries);
            Assert.False(vm.ToggleEnabledCommand.CanExecute(entry));
            await vm.ToggleEnabledCommand.ExecuteAsync(entry); Assert.Equal(0, catalog.SetEnabledCalls);
            await Task.Run(() => catalog.Publish(new([], false, "changed")));
            Assert.Single(vm.Entries);
            vm.Dispose(); context.Drain(); Assert.Single(vm.Entries); // Late callback cannot revive disposed UI.
        }
    }
    private sealed class QueuedContext : SynchronizationContext
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> _pending = new();
        public override void Post(SendOrPostCallback callback, object? state) => _pending.Enqueue(() => callback(state));
        public void Drain() { while (_pending.TryDequeue(out var action)) action(); }
    }
    [Fact]
    public void Missing_evidence_is_unverified_and_never_inferred_from_healthy_state()
    {
        var entry = new PluginEntryViewModel("community.test", "Test", false, true, true,
            PluginHealth.Healthy, "已启用", new("0.1.0", "community", []));
        Assert.Contains("尚未取得", entry.RiskSummary);
        Assert.Contains("未验证", entry.IsolationSummary);
        Assert.Contains("不代表", entry.RiskSummary);
    }
    [Theory]
    [InlineData(PluginRiskReviewStatus.NoKnownRisk, "未发现已知风险")]
    [InlineData(PluginRiskReviewStatus.Incomplete, "未完成")]
    [InlineData(PluginRiskReviewStatus.RiskDetected, "发现风险")]
    [InlineData(PluginRiskReviewStatus.Rejected, "拒绝")]
    public void Review_scope_and_three_independent_guarantees_remain_visible(PluginRiskReviewStatus status, string expected)
    {
        var review = new PluginSafetySnapshot(status, "metadata only", "test-rule", ["native code not inspected"],
            PluginIsolationSupport.Supported, PluginIsolationSupport.Supported, PluginIsolationSupport.NotProvided);
        var entry = new PluginEntryViewModel("community.test", "Test", false, true, true,
            PluginHealth.Healthy, "已启用", new("0.1.0", "community", []), review);
        Assert.Contains(expected, entry.RiskSummary);
        Assert.Contains("metadata only", entry.RiskSummary);
        Assert.Contains("native code not inspected", entry.RiskSummary);
        Assert.Contains("恶意代码安全隔离：未提供", entry.IsolationSummary);
        Assert.Contains("受管资源归属：支持", entry.IsolationSummary);
    }
}
