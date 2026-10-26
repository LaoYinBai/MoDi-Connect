namespace MoDi.App.Contracts.Plugins;

/// <summary>Open provider identity, independent of legacy TransportKind and physical connections.</summary>
public readonly record struct TransportProviderId
{
    private TransportProviderId(string value) => Value = value;
    public string Value { get; }

    public static TransportProviderId Parse(string value) => TryParse(value, out var id)
        ? id : throw new FormatException("Transport provider ID must be canonical.");

    public static bool TryParse(string? value, out TransportProviderId id)
    {
        if (!CanonicalPluginIdentifier.IsValid(value)) { id = default; return false; }
        id = new TransportProviderId(value!);
        return true;
    }

    public override string ToString() => Value ?? string.Empty;
}
