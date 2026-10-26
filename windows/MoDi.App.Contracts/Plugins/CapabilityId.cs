namespace MoDi.App.Contracts.Plugins;

/// <summary>Names an extensible public capability, not a permission grant.</summary>
public readonly record struct CapabilityId
{
    private CapabilityId(string value) => Value = value;
    public string Value { get; }

    public static CapabilityId Parse(string value) => TryParse(value, out var id)
        ? id : throw new FormatException("Capability ID must be canonical.");

    public static bool TryParse(string? value, out CapabilityId id)
    {
        if (!CanonicalPluginIdentifier.IsValid(value)) { id = default; return false; }
        id = new CapabilityId(value!);
        return true;
    }

    public override string ToString() => Value ?? string.Empty;
}
