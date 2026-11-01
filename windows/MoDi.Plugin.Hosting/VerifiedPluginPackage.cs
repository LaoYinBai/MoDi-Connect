using System.IO.Compression;
using System.Security.Cryptography;

namespace MoDi.Plugin.Hosting;

/// <summary>Exact-byte, bounded ZIP snapshot. Integrity is relative to the caller's expected hash, not source trust.</summary>
public sealed class VerifiedPluginPackage
{
    private readonly byte[] _archive;
    private readonly IReadOnlyDictionary<string, byte[]> _files;
    private VerifiedPluginPackage(byte[] archive, string sha256, PluginPackageDeclaration declaration, Dictionary<string, byte[]> files)
    { _archive = archive; Sha256 = sha256; Declaration = declaration; _files = files; }
    public string Sha256 { get; }
    public int ArchiveSize => _archive.Length;
    public PluginPackageDeclaration Declaration { get; }

    public static VerifiedPluginPackage Read(ReadOnlyMemory<byte> archive, string expectedSha256, string expectedPlatform)
    {
        if (archive.Length is 0 or > 134217728 || expectedSha256 is not { Length: 64 } || !expectedSha256.All(Uri.IsHexDigit))
            throw new InvalidDataException("Invalid archive budget/hash");
        var bytes = archive.ToArray();
        var actualHash = SHA256.HashData(bytes);
        if (!CryptographicOperations.FixedTimeEquals(actualHash, Convert.FromHexString(expectedSha256)))
            throw new InvalidDataException("Package hash mismatch");
        using var zip = new ZipArchive(new MemoryStream(bytes, false), ZipArchiveMode.Read);
        if (zip.Entries.Count is < 2 or > 129) throw new InvalidDataException("Archive entry budget exceeded");
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
            if (!names.Add(entry.FullName) || entry.FullName.EndsWith('/') || ((entry.ExternalAttributes >> 16) & 0xf000) == 0xa000)
                throw new InvalidDataException("Duplicate/directory/linked archive entry");
        var manifestEntry = zip.Entries.SingleOrDefault(entry => entry.FullName == "plugin.json")
            ?? throw new InvalidDataException("Missing static plugin.json");
        var declaration = PluginPackageDeclaration.Parse(ReadEntry(manifestEntry, 262144));
        if (declaration.Platform != expectedPlatform || declaration.Files.Any(file => file.Path.Equals("plugin.json", StringComparison.OrdinalIgnoreCase)) ||
            declaration.Files.Count + 1 != zip.Entries.Count) throw new InvalidDataException("Platform or exact inventory mismatch");
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        foreach (var claim in declaration.Files)
        {
            var entry = zip.Entries.SingleOrDefault(entry => entry.FullName == claim.Path)
                ?? throw new InvalidDataException("Missing exact claimed file");
            if (entry.Length != claim.Size) throw new InvalidDataException("Declared file size mismatch");
            var payload = ReadEntry(entry, 33554432);
            if (!CryptographicOperations.FixedTimeEquals(SHA256.HashData(payload), Convert.FromHexString(claim.Sha256)))
                throw new InvalidDataException("Declared file hash mismatch");
            files.Add(claim.Path, payload);
        }
        return new VerifiedPluginPackage(bytes, Convert.ToHexString(actualHash).ToLowerInvariant(), declaration, files);
    }

    internal void WriteTo(string directory)
    {
        WriteFile(Path.Combine(directory, "package.zip"), _archive);
        var payloadRoot = Path.Combine(directory, "payload");
        Directory.CreateDirectory(payloadRoot);
        foreach (var (relative, bytes) in _files)
        {
            var destination = Path.Combine(payloadRoot, relative.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            WriteFile(destination, bytes);
        }
    }
    internal static void WriteFile(string path, byte[] bytes)
    {
        using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        file.Write(bytes); file.Flush(flushToDisk: true);
    }
    private static byte[] ReadEntry(ZipArchiveEntry entry, int maximum)
    {
        if (entry.Length < 0 || entry.Length > maximum) throw new InvalidDataException("Expanded archive entry budget exceeded");
        using var input = entry.Open();
        var result = new byte[(int)entry.Length];
        input.ReadExactly(result);
        if (input.ReadByte() != -1) throw new InvalidDataException("Expanded entry length mismatch");
        return result;
    }
}
