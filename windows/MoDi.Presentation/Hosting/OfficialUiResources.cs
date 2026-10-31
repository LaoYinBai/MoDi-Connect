using Avalonia;
using Avalonia.Markup.Xaml.Styling;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;

namespace MoDi.Presentation.Hosting;

/// <summary>Only resources installed by this mount are removed. Host resources are borrowed.</summary>
internal sealed class OfficialUiResources : IDisposable
{
    private readonly Application _application;
    private readonly List<IStyle> _styles = [];
    private readonly ResourceInclude? _dictionary;
    private readonly ThemeVariant? _theme;
    private readonly Dictionary<string, (bool Exists, object? Value)> _local = [];
    private static readonly string[] Keys = ["SurfaceBg", "SurfaceCard", "SurfaceCardSecondary", "TextPrimary", "TextSecondary", "TextMuted",
        "AccentPrimary", "AccentBg", "BorderDefault", "MeterTrack", "StagePaperBrush", "StageInkBrush", "Success",
        "ReduceMotion", "FeatureRailWidth", "BackgroundDisplayName"];
    public OfficialUiResources(Application application)
    {
        _application = application; _theme = application.RequestedThemeVariant;
        foreach (var key in Keys) { var exists = application.Resources.TryGetValue(key, out var value); _local[key] = (exists, value); }
        if (!application.Styles.OfType<FluentTheme>().Any()) { var theme = new FluentTheme(); application.Styles.Add(theme); _styles.Add(theme); }
        var uri = new Uri("avares://MoDi.Presentation/Styles/PresentationResources.axaml");
        if (!application.Resources.MergedDictionaries.OfType<ResourceInclude>().Any(item => item.Source == uri))
        {
            _dictionary = new ResourceInclude(uri) { Source = uri }; application.Resources.MergedDictionaries.Add(_dictionary);
        }
        var styles = new Uri("avares://MoDi.Presentation/Styles/PresentationStyles.axaml");
        if (!application.Styles.OfType<StyleInclude>().Any(item => item.Source == styles))
        {
            var include = new StyleInclude(styles) { Source = styles }; application.Styles.Add(include); _styles.Add(include);
        }
    }
    public void Dispose()
    {
        foreach (var style in _styles) _application.Styles.Remove(style);
        if (_dictionary != null) _application.Resources.MergedDictionaries.Remove(_dictionary);
        foreach (var (key, entry) in _local) { if (entry.Exists) _application.Resources[key] = entry.Value; else _application.Resources.Remove(key); }
        _application.RequestedThemeVariant = _theme;
    }
}
