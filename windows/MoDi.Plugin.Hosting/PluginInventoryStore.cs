using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

public sealed record PluginSelection(int SchemaVersion, string Id, string Version, string Publisher, string Source, string PackageSha256);
public enum PluginInstallStage { Prepared, Stopping, Activating, Committed, PendingRestart, StopFailed, ActivationFailed, CleanupFailed, Uninstalled, OldStopped, ReadyToCommit, ReadyToRemove, RemovalPendingRestart }
public sealed record PluginInstallOperation(int SchemaVersion, string Id, string? PreviousHash, string CandidateHash, PluginInstallStage Stage);
public sealed class PreparedPluginPackage
{
    internal PreparedPluginPackage(VerifiedPluginPackage package, PluginSource source, string directory)
    { Package = package; Source = source; InventoryDirectory = directory; }
    public VerifiedPluginPackage Package { get; }
    public PluginSource Source { get; }
    public string InventoryDirectory { get; }
}

/// <summary>Host-only data store. Preparing never executes/selects code. Selection is committed only by the lifecycle coordinator.
/// Files are never overwritten in an installed inventory. Re-read verifies bytes; directories are not a malicious-code sandbox.</summary>
public sealed partial class PluginInventoryStore
{
    private readonly string _root, _platform;
    private static readonly JsonSerializerOptions Json = new() { MaxDepth = 4, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };
    public PluginInventoryStore(string root, string platform)
    {
        if (!Path.IsPathFullyQualified(root) || platform is not "windows-managed" and not "android-dex")
            throw new ArgumentException("An absolute owned root and supported platform are required");
        _root = Path.GetFullPath(root); _platform = platform;
        CheckUnlinked(_root);
        Directory.CreateDirectory(_root); CheckUnlinked(_root);
        foreach (var part in new[] { "staging", "inventories", "selected", "data", "ownership", "decisions" }) EnsureDirectory(Path.Combine(_root, part));
    }

    public PreparedPluginPackage Prepare(VerifiedPluginPackage package, PluginSource source)
    {
        if (package.Declaration.Platform != _platform) throw new InvalidDataException("Wrong platform");
        var id = package.Declaration.Manifest.Id;
        using var writer = Writer(id);
        ValidateBinding(ReadSelection(id), package, source);
        ValidateBinding(ReadOwnership(id), package, source);
        var destination = Inventory(package);
        if (Directory.Exists(destination)) return ReadInventory(destination, package.Sha256, source);
        var stage = Path.Combine(_root, "staging", Guid.NewGuid().ToString("N"));
        EnsureDirectory(stage);
        package.WriteTo(stage);
        WriteReceipt(Path.Combine(stage, "source.json"), Receipt(package, source), replace: false);
        // Validate the completed staging tree before it becomes a reusable inventory. No selection is changed here.
        ReadInventory(stage, package.Sha256, source);
        EnsureDirectory(Path.GetDirectoryName(destination)!);
        CheckUnlinked(stage); CheckUnlinked(destination);
        Directory.Move(stage, destination);
        return ReadInventory(destination, package.Sha256, source);
    }

    public PluginSelection? ReadSelection(PluginId id)
    {
        ValidateId(id);
        var path = Path.Combine(_root, "selected", id.Value + ".json");
        CheckUnlinked(path);
        if (!File.Exists(path)) return null;
        var receipt = ReadReceipt(path);
        if (receipt.Id != id.Value) throw new InvalidDataException("Selection identity mismatch");
        return receipt;
    }
    public IReadOnlyList<PluginId> SelectionIds()
    {
        var directory = Path.Combine(_root, "selected"); CheckUnlinked(directory);
        var paths = Directory.EnumerateFiles(directory, "*.json").Where(path => !path.EndsWith(".operation.json", StringComparison.Ordinal)).Take(129).ToArray();
        if (paths.Length > 128) throw new InvalidDataException("Selection budget exceeded");
        var ids = new List<PluginId>();
        foreach (var path in paths)
        {
            CheckUnlinked(path);
            if (!PluginId.TryParse(Path.GetFileNameWithoutExtension(path), out var id)) throw new InvalidDataException("Invalid selection filename");
            ids.Add(id);
        }
        return Array.AsReadOnly(ids.OrderBy(id => id.Value, StringComparer.Ordinal).ToArray());
    }

    public PreparedPluginPackage? ReadSelectedPackage(PluginId id)
    {
        var selected = ReadSelection(id);
        if (selected == null) return null;
        var directory = Path.Combine(_root, "inventories", selected.Id, selected.Version, selected.PackageSha256);
        var prepared = ReadInventory(directory, selected.PackageSha256, PluginSource.Parse(selected.Source));
        if (Receipt(prepared.Package, prepared.Source) != selected) throw new InvalidDataException("Selection differs from verified inventory");
        return prepared;
    }

    public string DataDirectory(PluginId id)
    {
        return EnsureDirectory(DataPath(id));
    }
    /// <summary>Native provider path only; contains no I/O and is never an SDK return value.</summary>
    public string DataPath(PluginId id) { ValidateId(id); return Path.Combine(_root, "data", id.Value); }
    public void ReserveOwnership(PreparedPluginPackage candidate)
    {
        using var writer = Writer(candidate.Package.Declaration.Manifest.Id);
        if (!Path.GetFullPath(candidate.InventoryDirectory).Equals(Inventory(candidate.Package), StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Foreign inventory cannot reserve a data owner");
        ReserveOwnershipCore(candidate);
    }
    private PluginSelection? ReadOwnership(PluginId id)
    {
        var path = Path.Combine(_root, "ownership", id.Value + ".json"); CheckUnlinked(path);
        return File.Exists(path) ? ReadReceipt(path) : null;
    }
    private void ReserveOwnershipCore(PreparedPluginPackage candidate)
    {
        var id = candidate.Package.Declaration.Manifest.Id;
        var owner = ReadOwnership(id); ValidateBinding(owner, candidate.Package, candidate.Source);
        if (owner == null) WriteReceipt(Path.Combine(_root, "ownership", id.Value + ".json"), Receipt(candidate.Package, candidate.Source), replace: false);
    }

    /// <summary>Per-plugin operation lock; never the global host/service lock. OS releases it if this process exits.</summary>
    public IDisposable BeginOperation(PluginId id)
    {
        ValidateId(id); var path = Path.Combine(_root, "selected", id.Value + ".operation.lock"); CheckUnlinked(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    public PluginInstallOperation? ReadOperation(PluginId id)
    {
        ValidateId(id); var path = Path.Combine(_root, "selected", id.Value + ".operation.json"); CheckUnlinked(path);
        if (!File.Exists(path)) return null;
        if (new FileInfo(path).Length > 4096) throw new InvalidDataException("Operation record budget exceeded");
        try
        {
            var operation = JsonSerializer.Deserialize<PluginInstallOperation>(File.ReadAllBytes(path), Json)
                ?? throw new InvalidDataException("Missing operation record");
            ValidateOperation(operation);
            if (operation.Id != id.Value) throw new InvalidDataException("Operation owner mismatch");
            // Selection is the last authoritative write. Resolve a completed pointer switch without another journal write.
            var selected = ReadSelection(id);
            if (operation.Stage == PluginInstallStage.ReadyToCommit && selected?.PackageSha256 == operation.CandidateHash)
                return operation with { Stage = PluginInstallStage.Committed };
            if (operation.Stage == PluginInstallStage.ReadyToRemove && selected == null)
                return operation with { Stage = PluginInstallStage.Uninstalled };
            if (operation.Stage == PluginInstallStage.PendingRestart && selected?.PackageSha256 != operation.CandidateHash)
                return operation with { Stage = PluginInstallStage.Prepared };
            return operation;
        }
        catch (JsonException error) { throw new InvalidDataException("Corrupt operation record", error); }
    }
    public void WriteOperation(PluginInstallOperation operation)
    {
        ValidateOperation(operation);
        var path = Path.Combine(_root, "selected", operation.Id + ".operation.json"); CheckUnlinked(path);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        VerifiedPluginPackage.WriteFile(temporary, JsonSerializer.SerializeToUtf8Bytes(operation, Json));
        CheckUnlinked(path); File.Move(temporary, path, overwrite: true);
    }
    public void RemoveSelection(PluginId id, string expectedHash)
    {
        using var writer = Writer(id);
        if (ReadSelection(id)?.PackageSha256 != expectedHash) throw new InvalidOperationException("Selection changed before removal");
        var path = Path.Combine(_root, "selected", id.Value + ".json"); CheckUnlinked(path);
        File.Delete(path); // A single verified owned pointer only; inventory and user data are retained.
    }
    private static void ValidateOperation(PluginInstallOperation operation)
    {
        if (operation.SchemaVersion != 1 || !PluginId.TryParse(operation.Id, out _) || !Enum.IsDefined(operation.Stage) ||
            operation.CandidateHash is not { Length: 64 } || !operation.CandidateHash.All(Uri.IsHexDigit) ||
            (operation.PreviousHash != null && (operation.PreviousHash.Length != 64 || !operation.PreviousHash.All(Uri.IsHexDigit))))
            throw new InvalidDataException("Invalid operation record");
    }

    /// <summary>Optimistic last-write step. Caller must complete admission and actual lifecycle before calling.</summary>
    public void CommitSelection(PreparedPluginPackage candidate, string? expectedPreviousHash)
    {
        var package = candidate.Package;
        var id = package.Declaration.Manifest.Id;
        using var writer = Writer(id);
        var current = ReadSelection(id);
        if (current?.PackageSha256 != expectedPreviousHash) throw new InvalidOperationException("Selection changed since operation began");
        ValidateBinding(current, package, candidate.Source);
        var expectedDirectory = Inventory(package);
        if (!Path.GetFullPath(candidate.InventoryDirectory).Equals(expectedDirectory, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Candidate does not belong to this store");
        var verified = ReadInventory(expectedDirectory, package.Sha256, candidate.Source);
        if (Receipt(verified.Package, verified.Source) != Receipt(package, candidate.Source)) throw new InvalidDataException("Candidate changed");
        ReserveOwnershipCore(candidate);
        WriteReceipt(Path.Combine(_root, "selected", id.Value + ".json"), Receipt(package, candidate.Source), replace: true);
    }

    private PreparedPluginPackage ReadInventory(string directory, string hash, PluginSource source)
    {
        CheckUnlinked(directory);
        var receipt = ReadReceipt(Path.Combine(directory, "source.json"));
        var archivePath = Path.Combine(directory, "package.zip"); CheckUnlinked(archivePath);
        using var archive = new FileStream(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (archive.Length is 0 or > 134217728) throw new InvalidDataException("Stored archive budget exceeded");
        var bytes = new byte[(int)archive.Length]; archive.ReadExactly(bytes);
        var package = VerifiedPluginPackage.Read(bytes, hash, _platform);
        if (receipt != Receipt(package, source)) throw new InvalidDataException("Stored source binding mismatch");
        var payloadRoot = Path.Combine(directory, "payload");
        var actual = EnumerateFiles(payloadRoot).ToArray();
        var claims = package.Declaration.Files;
        if (actual.Length != claims.Count) throw new InvalidDataException("Stored payload file set changed");
        foreach (var claim in claims)
        {
            var path = Path.Combine(payloadRoot, claim.Path.Replace('/', Path.DirectorySeparatorChar)); CheckUnlinked(path);
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length != claim.Size || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(file), Convert.FromHexString(claim.Sha256)))
                throw new InvalidDataException("Stored payload changed");
        }
        return new PreparedPluginPackage(package, source, directory);
    }

    private string Inventory(VerifiedPluginPackage package) => Path.Combine(_root, "inventories", package.Declaration.Manifest.Id.Value,
        package.Declaration.Manifest.Version, package.Sha256);
    private FileStream Writer(PluginId id)
    {
        ValidateId(id); var path = Path.Combine(_root, "selected", id.Value + ".lock"); CheckUnlinked(path);
        return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    }
    private static PluginSelection Receipt(VerifiedPluginPackage package, PluginSource source) => new(1,
        package.Declaration.Manifest.Id.Value, package.Declaration.Manifest.Version, package.Declaration.Manifest.Publisher, source.Identity, package.Sha256);
    private static void ValidateBinding(PluginSelection? prior, VerifiedPluginPackage package, PluginSource source)
    {
        if (prior == null) return;
        new InstalledPluginBinding(PluginId.Parse(prior.Id), prior.Publisher, PluginSource.Parse(prior.Source)).ValidateReplacement(package.Declaration, source);
        if (prior.Version == package.Declaration.Manifest.Version && prior.PackageSha256 != package.Sha256)
            throw new InvalidDataException("A published plugin version cannot silently change bytes");
    }
    private static PluginSelection ReadReceipt(string path)
    {
        CheckUnlinked(path);
        if (new FileInfo(path).Length > 4096) throw new InvalidDataException("Receipt budget exceeded");
        try
        {
            var bytes = File.ReadAllBytes(path);
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 4 });
            if (document.RootElement.EnumerateObject().GroupBy(property => property.Name, StringComparer.Ordinal).Any(group => group.Count() != 1))
                throw new InvalidDataException("Duplicate receipt field");
            var receipt = JsonSerializer.Deserialize<PluginSelection>(bytes, Json) ?? throw new InvalidDataException("Missing receipt");
            if (receipt.SchemaVersion != 1 || !PluginId.TryParse(receipt.Id, out _) || !PluginId.TryParse(receipt.Publisher, out _) ||
                receipt.Version is not { Length: > 0 and <= 128 } || !PluginPackageDeclaration.CanonicalVersion(receipt.Version) ||
                receipt.PackageSha256 is not { Length: 64 } || receipt.PackageSha256.Any(character => !char.IsAsciiHexDigitLower(character) && !char.IsAsciiDigit(character)))
                throw new InvalidDataException("Invalid receipt identity");
            _ = PluginSource.Parse(receipt.Source);
            return receipt;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or ArgumentException)
        { throw new InvalidDataException("Corrupt receipt", error); }
    }
    private static void WriteReceipt(string path, PluginSelection receipt, bool replace)
    {
        CheckUnlinked(path);
        var bytes = JsonSerializer.SerializeToUtf8Bytes(receipt, Json);
        if (!replace) { VerifiedPluginPackage.WriteFile(path, bytes); return; }
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        VerifiedPluginPackage.WriteFile(temporary, bytes);
        CheckUnlinked(path);
        File.Move(temporary, path, overwrite: true);
    }
    private static string EnsureDirectory(string directory)
    { CheckUnlinked(directory); Directory.CreateDirectory(directory); CheckUnlinked(directory); return directory; }
    private static void ValidateId(PluginId id)
    { if (!PluginId.TryParse(id.Value, out _)) throw new InvalidDataException("Invalid owner ID"); }
    private static void CheckUnlinked(string path)
    {
        for (var current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
        {
            try { if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked storage path"); }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }
    private static IEnumerable<string> EnumerateFiles(string root)
    {
        var stack = new Stack<string>(); stack.Push(root); var count = 0;
        while (stack.TryPop(out var directory))
        {
            CheckUnlinked(directory);
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
            {
                if (++count > 256) throw new InvalidDataException("Stored payload entry budget exceeded");
                CheckUnlinked(path);
                if (Directory.Exists(path)) stack.Push(path); else yield return path;
            }
        }
    }
}
