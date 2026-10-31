using System.Collections.ObjectModel;
using MoDi.App.Contracts;
using MoDi.Presentation.Infrastructure;

namespace MoDi.Presentation.Settings;

public sealed class PluginManagerCardViewModel : ObservableObject, IDisposable
{
    private readonly IPluginCatalogService _plugins;
    private readonly ObservableCollection<PluginEntryViewModel> _entries = [];
    private bool _canImportExternal;
    private string _capabilityMessage = string.Empty;
    private string? _feedbackText;
    private string? _errorCode;
    private string? _errorMessage;
    private bool _disposed;
    private readonly SynchronizationContext? _uiContext = SynchronizationContext.Current;
    private string? _importReviewSummary;

    public PluginManagerCardViewModel(IPluginCatalogService plugins)
    {
        _plugins = plugins ?? throw new ArgumentNullException(nameof(plugins));
        Entries = new ReadOnlyObservableCollection<PluginEntryViewModel>(_entries);
        ImportCommand = new AsyncRelayCommand(ImportAsync, () => CanImportExternal && !_disposed);
        ToggleEnabledCommand = new AsyncRelayCommand<PluginEntryViewModel>(
            ToggleEnabledAsync,
            entry => entry is { CanToggle: true } && !_disposed);
        UninstallCommand = new AsyncRelayCommand<PluginEntryViewModel>(
            UninstallAsync,
            entry => entry is { CanUninstall: true, IsBuiltIn: false } && !_disposed);
        ApplySnapshot(plugins.Snapshot);
        plugins.SnapshotChanged += OnSnapshotChanged;
    }

    public ReadOnlyObservableCollection<PluginEntryViewModel> Entries { get; }
    public AsyncRelayCommand ImportCommand { get; }
    public AsyncRelayCommand<PluginEntryViewModel> ToggleEnabledCommand { get; }
    public AsyncRelayCommand<PluginEntryViewModel> UninstallCommand { get; }

    public bool CanImportExternal
    {
        get => _canImportExternal;
        private set
        {
            if (SetProperty(ref _canImportExternal, value))
                ImportCommand.RaiseCanExecuteChanged();
        }
    }

    public string CapabilityMessage { get => _capabilityMessage; private set => SetProperty(ref _capabilityMessage, value); }
    public string? FeedbackText { get => _feedbackText; private set => SetProperty(ref _feedbackText, value); }
    public string? ErrorCode { get => _errorCode; private set => SetProperty(ref _errorCode, value); }
    public string? ErrorMessage
    {
        get => _errorMessage;
        private set
        {
            if (SetProperty(ref _errorMessage, value))
                OnPropertyChanged(nameof(HasError));
        }
    }
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public string? ImportReviewSummary
    {
        get => _importReviewSummary;
        private set { if (SetProperty(ref _importReviewSummary, value)) OnPropertyChanged(nameof(HasImportReview)); }
    }
    public bool HasImportReview => ImportReviewSummary != null;

    public void Dispose()
    {
        if (_disposed)
            return;

        _disposed = true;
        _plugins.SnapshotChanged -= OnSnapshotChanged;
        ImportCommand.RaiseCanExecuteChanged();
        ToggleEnabledCommand.RaiseCanExecuteChanged();
        UninstallCommand.RaiseCanExecuteChanged();
    }

    private Task ImportAsync(CancellationToken cancellationToken) => RunOperationAsync(
        token => _plugins.ImportAsync(token),
        "PRESENTATION_PLUGIN_IMPORT",
        "无法导入插件",
        "插件导入已完成",
        cancellationToken);

    private Task ToggleEnabledAsync(PluginEntryViewModel? entry, CancellationToken cancellationToken) =>
        entry is null || !entry.CanToggle
            ? Task.CompletedTask
            : RunOperationAsync(
                token => _plugins.SetEnabledAsync(entry.Id, !entry.IsEnabled, token),
                "PRESENTATION_PLUGIN_TOGGLE",
                "无法更改插件状态",
                entry.IsEnabled ? "插件已停用" : "插件已启用",
                cancellationToken);

    private Task UninstallAsync(PluginEntryViewModel? entry, CancellationToken cancellationToken) =>
        entry is null || entry.IsBuiltIn || !entry.CanUninstall
            ? Task.CompletedTask
            : RunOperationAsync(
                token => _plugins.UninstallAsync(entry.Id, token),
                "PRESENTATION_PLUGIN_UNINSTALL",
                "无法卸载插件",
                "插件已卸载",
                cancellationToken);

    private async Task RunOperationAsync(
        Func<CancellationToken, Task<OperationResult>> operation,
        string exceptionCode,
        string exceptionMessage,
        string successMessage,
        CancellationToken cancellationToken)
    {
        SetError(null, null);
        try
        {
            var result = await operation(cancellationToken);
            if (!result.IsSuccess)
            {
                SetError(result.ErrorCode, result.UserMessage);
                return;
            }

            FeedbackText = successMessage;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception)
        {
            SetError(exceptionCode, exceptionMessage);
        }
    }

    private void OnSnapshotChanged(PluginCatalogSnapshot snapshot)
    {
        if (_uiContext != null && !ReferenceEquals(_uiContext, SynchronizationContext.Current))
            _uiContext.Post(_ => ApplySnapshot(snapshot), null);
        else ApplySnapshot(snapshot);
    }

    private void ApplySnapshot(PluginCatalogSnapshot snapshot)
    {
        if (_disposed)
            return;

        CanImportExternal = snapshot.CanImportExternal;
        CapabilityMessage = snapshot.CapabilityMessage;
        ImportReviewSummary = snapshot.LastImportReview == null ? null :
            "最近导入检查（不代表已安装）\n" + PluginEntryViewModel.DescribeRisk(snapshot.LastImportReview);
        _entries.Clear();
        foreach (var entry in snapshot.Entries)
        {
            _entries.Add(new PluginEntryViewModel(
                entry.Id,
                entry.DisplayName,
                entry.IsBuiltIn,
                entry.IsEnabled,
                entry.CanUninstall,
                entry.Health,
                entry.Detail,
                entry.Developer,
                entry.Safety,
                entry.CanToggle));
        }

        ToggleEnabledCommand.RaiseCanExecuteChanged();
        UninstallCommand.RaiseCanExecuteChanged();
    }

    private void SetError(string? code, string? message)
    {
        ErrorCode = code;
        ErrorMessage = message;
    }
}

public sealed record PluginEntryViewModel(
    string Id,
    string DisplayName,
    bool IsBuiltIn,
    bool IsEnabled,
    bool CanUninstall,
    PluginHealth Health,
    string Detail,
    PluginDeveloperMetadata Developer,
    PluginSafetySnapshot? Safety = null,
    bool CanToggle = true)
{
    public string BuiltInLabel => IsBuiltIn ? "内置插件 · 不可卸载" : "外部插件";
    public string RiskSummary => DescribeRisk(Safety);
    public static string DescribeRisk(PluginSafetySnapshot? safety)
    {
            var status = safety?.Status switch
            {
                PluginRiskReviewStatus.NoKnownRisk => "未发现已知风险",
                PluginRiskReviewStatus.RiskDetected => "发现风险",
                PluginRiskReviewStatus.Rejected => "审查拒绝",
                PluginRiskReviewStatus.Incomplete => "风险审查未完成",
                PluginRiskReviewStatus.NotReviewed => "尚未审查",
                _ => "尚未取得风险审查证据",
            };
            var scope = string.IsNullOrWhiteSpace(safety?.Coverage) ? "" : $" · 范围：{safety.Coverage}";
            var rules = string.IsNullOrWhiteSpace(safety?.RuleVersion) ? "" : $" · 规则：{safety.RuleVersion}";
            var findings = safety?.Findings.Count > 0 ? "\n" + string.Join("\n", safety.Findings) : "";
            return status + scope + rules + findings + "\n审查不代表插件绝对安全。";
    }
    public string IsolationSummary =>
        $"安装隔离：{Support(Safety?.InstallationIsolation)} · 受管资源归属：{Support(Safety?.ResourceOwnership)} · 恶意代码安全隔离：{Support(Safety?.MaliciousCodeIsolation)}";
    private static string Support(PluginIsolationSupport? value) => value switch
    {
        PluginIsolationSupport.Supported => "支持",
        PluginIsolationSupport.NotProvided => "未提供",
        _ => "未验证",
    };
}
