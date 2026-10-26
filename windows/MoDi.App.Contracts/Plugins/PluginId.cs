namespace MoDi.App.Contracts.Plugins;

/// <summary>A stable plugin identifier. Parsing establishes syntax, never trust or authority.</summary>
public readonly record struct PluginId
{
    private PluginId(string value) => Value = value;
    public string Value { get; }

    public static PluginId Parse(string value) => TryParse(value, out var id)
        ? id : throw new FormatException("Plugin ID must be a canonical lowercase identifier.");

    public static bool TryParse(string? value, out PluginId id)
    {
        if (!CanonicalPluginIdentifier.IsValid(value)) { id = default; return false; }
        id = new PluginId(value!);
        return true;
    }

    public override string ToString() => Value ?? string.Empty;
}
