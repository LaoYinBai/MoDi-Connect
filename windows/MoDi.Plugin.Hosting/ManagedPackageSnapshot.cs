using System.Collections.ObjectModel;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

public sealed record PackageFileClaim(string Path, long Size, string Sha256);

/// <summary>
/// Immutable, exact-byte managed inventory for loading experiments and host admission.
/// Hash matching proves integrity relative to supplied claims, NOT source trust or code safety.
/// Never loads code during capture. A reviewed installation/activation policy is still required.
/// </summary>
public sealed class ManagedPackageSnapshot
{
    private const int MaximumFiles = 128;
    private const long MaximumFileBytes = 32 * 1024 * 1024;
    private const long MaximumPackageBytes = 128 * 1024 * 1024;
    private readonly Dictionary<string, AssemblyImage> _assemblies;
    private ManagedPackageSnapshot(Dictionary<string, AssemblyImage> assemblies) => _assemblies = assemblies;
    public IReadOnlyCollection<string> AssemblyNames => Array.AsReadOnly(_assemblies.Keys.Order(StringComparer.Ordinal).ToArray());

    public static ManagedPackageSnapshot Capture(string inventoryDirectory, IEnumerable<PackageFileClaim> claims)
    {
        ArgumentNullException.ThrowIfNull(claims);
        if (!Path.IsPathFullyQualified(inventoryDirectory)) throw new InvalidDataException("Inventory must be absolute");
        var root = Path.GetFullPath(inventoryDirectory);
        for (var ancestor = new DirectoryInfo(root); ancestor != null; ancestor = ancestor.Parent)
            if ((ancestor.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException("Inventory cannot traverse reparse points");

        var expected = claims.Take(MaximumFiles + 1).ToArray();
        if (expected.Length is 0 or > MaximumFiles || expected.Any(claim => claim is null))
            throw new InvalidDataException("Inventory file count is invalid");
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long total = 0;
        foreach (var claim in expected)
        {
            if (!CanonicalPath(claim.Path) || !paths.Add(claim.Path) || claim.Size < 0 || claim.Size > MaximumFileBytes ||
                claim.Sha256 is not { Length: 64 } || !claim.Sha256.All(Uri.IsHexDigit))
                throw new InvalidDataException("Invalid or duplicate file claim");
            total += claim.Size;
        }
        if (total > MaximumPackageBytes) throw new InvalidDataException("Inventory budget exceeded");
        var actual = EnumerateOwnedFiles(root).Select(path => Path.GetRelativePath(root, path).Replace('\\', '/')).ToArray();
        if (actual.Length != paths.Count || actual.Any(path => !paths.Contains(path)))
            throw new InvalidDataException("Inventory differs from exact declared file set");

        var assemblies = new Dictionary<string, AssemblyImage>(StringComparer.OrdinalIgnoreCase);
        foreach (var claim in expected)
        {
            var path = Path.GetFullPath(claim.Path, root);
            var relative = Path.GetRelativePath(root, path);
            if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
                throw new InvalidDataException("File escaped inventory");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length != claim.Size) throw new InvalidDataException("File size mismatch");
            var bytes = new byte[(int)claim.Size];
            stream.ReadExactly(bytes);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(bytes), Convert.FromHexString(claim.Sha256)))
                throw new InvalidDataException("File hash mismatch");
            if (Path.GetExtension(path) != ".dll") continue;
            try
            {
                using var image = new PEReader(new MemoryStream(bytes, writable: false));
                if (!image.HasMetadata) throw new InvalidDataException("Native libraries require separate restart admission");
                var metadata = image.GetMetadataReader();
                if (!metadata.IsAssembly) throw new InvalidDataException("Not a managed assembly");
                var definition = metadata.GetAssemblyDefinition();
                var name = metadata.GetString(definition.Name);
                if (name.Equals(typeof(IPlugin).Assembly.GetName().Name, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Duplicate host SDK is forbidden");
                if (!assemblies.TryAdd(name, new AssemblyImage(bytes, definition.Version)))
                    throw new InvalidDataException("Duplicate assembly identity in package");
            }
            catch (BadImageFormatException error) { throw new InvalidDataException("Invalid managed image", error); }
        }
        if (assemblies.Count == 0) throw new InvalidDataException("No managed plugin assembly");
        return new ManagedPackageSnapshot(assemblies);
    }

    internal bool TryImage(string name, out byte[] bytes, out Version version)
    {
        if (_assemblies.TryGetValue(name, out var image))
        {
            bytes = image.Bytes; version = image.Version; return true;
        }
        bytes = []; version = new Version(); return false;
    }

    private static bool CanonicalPath(string? path) => path is { Length: > 0 and <= 240 } &&
        !path.Contains('\\') && !path.Contains(':') && !path.StartsWith('/') &&
        path.Split('/').All(part => part.Length > 0 && part is not "." and not ".." &&
            part == part.Trim() && !part.EndsWith('.') && !part.Any(char.IsControl)) &&
        Path.GetExtension(path) is ".dll" or ".json";

    private static IEnumerable<string> EnumerateOwnedFiles(string root)
    {
        var pending = new Stack<string>();
        pending.Push(root);
        var count = 0;
        while (pending.TryPop(out var directory))
        foreach (var path in Directory.EnumerateFileSystemEntries(directory))
        {
            // Bound directory traversal as well as files; never follow a junction/symlink.
            if (++count > MaximumFiles * 2) throw new InvalidDataException("Inventory entry budget exceeded");
            var attributes = File.GetAttributes(path);
            if ((attributes & FileAttributes.ReparsePoint) != 0) throw new InvalidDataException("Linked inventory entry");
            if ((attributes & FileAttributes.Directory) != 0) pending.Push(path);
            else yield return path;
        }
    }

    private sealed record AssemblyImage(byte[] Bytes, Version Version);
}
