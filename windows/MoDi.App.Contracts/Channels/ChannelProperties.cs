using System.Text;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Channels;

public sealed record ChannelProperty(string Name, string Value);
/// <summary>Immutable normalized application metadata for this one logical Channel. No serialization,
/// packet format, identity proof or executable instructions. Empty snapshot withdraws prior values.</summary>
public sealed class ChannelProperties
{
    public ChannelProperties(IEnumerable<ChannelProperty> values) {
        var items = values.Take(65).ToArray();
        if (items.Length > 64 || items.Any(item => item == null || !CapabilityId.TryParse(item.Name, out _) || item.Value == null || item.Value.Length > 2048) ||
            items.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != items.Length ||
            items.Sum(item => Encoding.UTF8.GetByteCount(item.Name) + Encoding.UTF8.GetByteCount(item.Value)) > 16384)
            throw new ArgumentException("Invalid Channel properties");
        Values = Array.AsReadOnly(items.OrderBy(item => item.Name, StringComparer.Ordinal).ToArray());
    }
    public IReadOnlyList<ChannelProperty> Values { get; }
}
