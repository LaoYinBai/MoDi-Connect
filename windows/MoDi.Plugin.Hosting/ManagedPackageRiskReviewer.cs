using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace MoDi.Plugin.Hosting;

/// <summary>Read-only platform metadata checks. Never an antivirus verdict, signature trust grant or sandbox.
/// No processes/elevation/network/sample upload. The result applies ONLY to the explicit coverage.</summary>
public static class ManagedPackageRiskReviewer
{
    public static PackageRiskReview Review(PreparedPluginPackage package)
    {
        const string coverage = "exact-inventory;managed-metadata;duplicate-SDK;public-entry-shape;native-declarations;malware-scan:not-performed";
        var findings = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            var declaration = package.Package.Declaration;
            var snapshot = ManagedPackageSnapshot.Capture(Path.Combine(package.InventoryDirectory, "payload"), declaration.Files);
            if (!snapshot.TryImage(declaration.EntryAssembly, out var entryBytes, out _)) throw new InvalidDataException("Missing entry assembly");
            using (var pe = new PEReader(new MemoryStream(entryBytes, false)))
            {
                var metadata = pe.GetMetadataReader();
                var entry = metadata.TypeDefinitions.Select(metadata.GetTypeDefinition).Where(type =>
                    metadata.GetString(type.Namespace) + "." + metadata.GetString(type.Name) == declaration.EntryType &&
                    (type.Attributes & TypeAttributes.VisibilityMask) == TypeAttributes.Public && (type.Attributes & TypeAttributes.Abstract) == 0).ToArray();
                if (entry.Length != 1 || !entry[0].GetMethods().Any(handle =>
                {
                    var method = metadata.GetMethodDefinition(handle);
                    if (metadata.GetString(method.Name) != ".ctor" || (method.Attributes & MethodAttributes.MemberAccessMask) != MethodAttributes.Public) return false;
                    var reader = metadata.GetBlobReader(method.Signature); var header = reader.ReadSignatureHeader();
                    if (header.IsGeneric) reader.ReadCompressedInteger();
                    return reader.ReadCompressedInteger() == 0;
                })) throw new InvalidDataException("Unsupported/missing public entry shape");
            }
            foreach (var name in snapshot.AssemblyNames)
            {
                snapshot.TryImage(name, out var bytes, out _);
                using var pe = new PEReader(new MemoryStream(bytes, false));
                var metadata = pe.GetMetadataReader();
                if (metadata.MethodDefinitions.Any(handle => (metadata.GetMethodDefinition(handle).Attributes & MethodAttributes.PinvokeImpl) != 0))
                    findings.Add("native-import-declaration");
            }
            return new(package.Package.Sha256, "nc2-managed-metadata.1", coverage,
                findings.Count == 0 ? PackageRiskStatus.NoKnownRisk : PackageRiskStatus.RiskDetected, findings);
        }
        catch (Exception error) when (error is IOException or BadImageFormatException or ArgumentException or InvalidOperationException)
        { return new(package.Package.Sha256, "nc2-managed-metadata.1", coverage, PackageRiskStatus.Rejected, ["metadata-rejected:" + error.GetType().Name]); }
    }
}
