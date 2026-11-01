using System.Text.Json;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

public sealed partial class PluginInventoryStore
{
    // A local acknowledgement is not a signature or protection against same-user hostile writes.
    // Restore still verifies the complete inventory and repeats current admission/risk checks.
    private sealed record Decision(int SchemaVersion, string Id, string PackageSha256, string ReviewFingerprint, bool Enabled);

    public void RecordDecision(PreparedPluginPackage package, PackageRiskReview review, PackageRiskApproval approval)
    {
        var id = package.Package.Declaration.Manifest.Id;
        using var writer = Writer(id);
        if (Path.GetFullPath(package.InventoryDirectory) != Inventory(package.Package)) throw new InvalidDataException("Foreign inventory");
        review.RequireBoundTo(package.Package.Sha256); approval.RequireBoundTo(review);
        WriteDecision(new(1, id.Value, package.Package.Sha256, approval.Fingerprint, true));
    }
    public bool HasCurrentApproval(PluginId id, PackageRiskReview review)
    {
        using var writer = Writer(id);
        var decision = ReadDecision(id);
        if (review.Status == PackageRiskStatus.Rejected || decision?.PackageSha256 != review.PackageSha256) return false;
        return decision.ReviewFingerprint == PackageRiskApproval.Acknowledge(review).Fingerprint;
    }
    public bool DesiredEnabled(PluginId id)
    {
        using var writer = Writer(id);
        var selected = ReadSelection(id); var decision = ReadDecision(id);
        return selected != null && selected.PackageSha256 == decision?.PackageSha256 && decision.Enabled;
    }
    public void SetDesiredEnabled(PluginId id, string expectedHash, bool enabled)
    {
        using var writer = Writer(id);
        var decision = ReadDecision(id);
        if (ReadSelection(id)?.PackageSha256 != expectedHash || decision?.PackageSha256 != expectedHash)
            throw new InvalidDataException("No matching reviewed selection");
        WriteDecision(decision with { Enabled = enabled });
    }
    private Decision? ReadDecision(PluginId id)
    {
        var path = Path.Combine(_root, "decisions", id.Value + ".json"); CheckUnlinked(path);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 4096) throw new InvalidDataException("Decision budget exceeded");
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.EnumerateObject().GroupBy(property => property.Name).Any(group => group.Count() != 1))
                throw new InvalidDataException("Duplicate decision field");
            var decision = JsonSerializer.Deserialize<Decision>(bytes, Json) ?? throw new InvalidDataException("Missing decision");
            if (decision.SchemaVersion != 1 || decision.Id != id.Value || !IsHash(decision.PackageSha256) || !IsHash(decision.ReviewFingerprint))
                throw new InvalidDataException("Invalid decision binding");
            return decision;
        }
        catch (JsonException error) { throw new InvalidDataException("Corrupt decision", error); }
    }
    private void WriteDecision(Decision decision)
    {
        var path = Path.Combine(_root, "decisions", decision.Id + ".json"); CheckUnlinked(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        VerifiedPluginPackage.WriteFile(temporary, JsonSerializer.SerializeToUtf8Bytes(decision, Json));
        CheckUnlinked(path); File.Move(temporary, path, overwrite: true);
    }
    private static bool IsHash(string? value) => value is { Length: 64 } && value.All(Uri.IsHexDigit);
}
