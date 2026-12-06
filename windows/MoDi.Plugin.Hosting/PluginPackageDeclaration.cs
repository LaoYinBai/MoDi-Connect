using System.Text.Json;
using System.Text.RegularExpressions;
using MoDi.App.Contracts.Plugins;

namespace MoDi.Plugin.Hosting;

/// <summary>Bounded static package declaration. Never loads an assembly, resolves a URL or runs install scripts.
/// Structural success is not compatibility, provenance authentication or execution admission.</summary>
public sealed class PluginPackageDeclaration
{
    private PluginPackageDeclaration(PluginManifest manifest, string platform, string assembly, string type,
        PackageFileClaim[] files)
    { Manifest = manifest; Platform = platform; EntryAssembly = assembly; EntryType = type; Files = Array.AsReadOnly(files); }
    public PluginManifest Manifest { get; }
    public string Platform { get; }
    public string EntryAssembly { get; }
    public string EntryType { get; }
    public IReadOnlyList<PackageFileClaim> Files { get; }

    public static PluginPackageDeclaration Parse(ReadOnlyMemory<byte> utf8)
    {
        if (utf8.Length is 0 or > 262144) throw new InvalidDataException("Manifest budget exceeded");
        try
        {
            using var document = JsonDocument.Parse(utf8, new JsonDocumentOptions { MaxDepth = 16 });
            RejectDuplicateProperties(document.RootElement);
            var root = document.RootElement;
            Fields(root, "schemaVersion", "id", "publisher", "version", "apiRange", "platform", "entry", "roles", "deployment",
                "providedCapabilities", "providedServices", "packageDependencies", "serviceDependencies", "remoteRequirements", "requestedPermissions", "files");
            var version = Text(root, "version", 128);
            if (!CanonicalVersion(version)) throw new InvalidDataException("Package version must be canonical SemVer");
            var platform = Text(root, "platform");
            if (platform is not "windows-managed" and not "android-dex") throw new InvalidDataException("Unsupported package platform");
            var entry = root.GetProperty("entry");
            Fields(entry, "assembly", "type");
            var assembly = Text(entry, "assembly");
            var type = Text(entry, "type");
            if (!Regex.IsMatch(assembly, @"\A[A-Za-z_][A-Za-z0-9_.-]{0,127}\z") || assembly.Contains("..", StringComparison.Ordinal) ||
                !Regex.IsMatch(type, @"\A[A-Za-z_][A-Za-z0-9_]*(?:[.+$][A-Za-z_][A-Za-z0-9_]*)*\z"))
                throw new InvalidDataException("Invalid static entry identity");
            var manifest = new PluginManifest
            {
                SchemaVersion = root.GetProperty("schemaVersion").GetInt32(),
                Id = PluginId.Parse(Text(root, "id")), Publisher = Text(root, "publisher"), Version = version, ApiRange = Text(root, "apiRange"),
                Roles = Items(root, "roles", required: true).Select(item => item.GetString() switch
                {
                    "business" => PluginRole.Business, "transport" => PluginRole.Transport,
                    "core-service" => PluginRole.CoreService, "ui" => PluginRole.Ui,
                    "data-pipeline" => PluginRole.DataPipeline, "policy" => PluginRole.Policy,
                    "external-bridge" => PluginRole.ExternalBridge,
                    _ => throw new InvalidDataException("Unknown plugin role"),
                }).ToArray(),
                Deployment = Text(root, "deployment") switch
                {
                    "single-end" => PluginDeployment.SingleEnd, "coordinated" => PluginDeployment.Coordinated,
                    _ => throw new InvalidDataException("Unknown deployment"),
                },
                ProvidedCapabilities = Items(root, "providedCapabilities").Select(item => CapabilityId.Parse(item.GetString()!)).ToArray(),
                ProvidedServices = Items(root, "providedServices").Select(item =>
                { Fields(item, "capabilityId", "contractVersion"); return new ProvidedService(CapabilityId.Parse(Text(item, "capabilityId")), Text(item, "contractVersion")); }).ToArray(),
                PackageDependencies = Items(root, "packageDependencies").Select(item =>
                { Fields(item, "pluginId", "versionRange", "optional"); return new PackageDependency(PluginId.Parse(Text(item, "pluginId")), Text(item, "versionRange"), Optional(item)); }).ToArray(),
                ServiceDependencies = Items(root, "serviceDependencies").Select(item =>
                { Fields(item, "capabilityId", "contractRange", "optional"); return new ServiceDependency(CapabilityId.Parse(Text(item, "capabilityId")), Text(item, "contractRange"), Optional(item)); }).ToArray(),
                RemoteRequirements = Items(root, "remoteRequirements").Select(item =>
                { Fields(item, "capabilityId", "contractRange", "companionPlugin"); return new RemoteCapabilityRequirement(CapabilityId.Parse(Text(item, "capabilityId")), Text(item, "contractRange"),
                    item.TryGetProperty("companionPlugin", out var companion) ? PluginId.Parse(companion.GetString()!) : null); }).ToArray(),
                RequestedPermissions = Items(root, "requestedPermissions").Select(item => item.GetString()!).ToArray(),
            };
            if (PluginManifestValidator.CheckShape(manifest).Count != 0) throw new InvalidDataException("Invalid static manifest shape");
            long total = 0;
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var files = Items(root, "files", required: true).Select(item =>
            {
                Fields(item, "path", "size", "sha256");
                var path = Text(item, "path", 240);
                var size = item.GetProperty("size").GetInt64();
                var hash = Text(item, "sha256", 64);
                if (!PortableContentPath(path, platform) || !paths.Add(path) || size < 0 || size > 32L * 1024 * 1024 ||
                    hash.Length != 64 || !hash.All(Uri.IsHexDigit)) throw new InvalidDataException("Invalid package inventory claim");
                total += size;
                return new PackageFileClaim(path, size, hash.ToLowerInvariant());
            }).ToArray();
            if (files.Length == 0 || total > 128L * 1024 * 1024) throw new InvalidDataException("Package inventory budget exceeded");
            return new PluginPackageDeclaration(manifest, platform, assembly, type, files);
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or ArgumentException or OverflowException)
        { throw new InvalidDataException("Malformed static plugin declaration", error); }
    }

    internal static bool CanonicalVersion(string value)
    {
        if (!Regex.IsMatch(value, @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z")) return false;
        var withoutMetadata = value.Split('+')[0];
        var dash = withoutMetadata.IndexOf('-');
        return dash < 0 || withoutMetadata[(dash + 1)..].Split('.').All(part =>
            part.Length == 1 || !part.All(char.IsAsciiDigit) || part[0] != '0');
    }

    internal static bool PortableContentPath(string path, string platform)
    {
        if (path.Length is 0 or > 240 || path.Contains('\\') || path.Contains(':') || path.StartsWith('/')) return false;
        var extension = Path.GetExtension(path);
        if (platform == "windows-managed" ? extension is not ".dll" and not ".json" : extension is not ".jar" and not ".json") return false;
        return path.Split('/').All(part => part.Length > 0 && part is not "." and not ".." && part == part.Trim() && !part.EndsWith('.') &&
            !part.Any(character => char.IsControl(character) || "<>\"|?*".Contains(character)) &&
            !Regex.IsMatch(part.Split('.')[0], @"\A(?:CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant));
    }
    private static JsonElement[] Items(JsonElement root, string name, bool required = false)
    {
        if (!root.TryGetProperty(name, out var array)) return required ? throw new InvalidDataException("Missing array") : [];
        if (array.ValueKind != JsonValueKind.Array || array.GetArrayLength() > 128) throw new InvalidDataException("Array budget exceeded");
        return array.EnumerateArray().ToArray();
    }
    private static string Text(JsonElement root, string name, int maximum = 256)
    {
        var value = root.GetProperty(name).GetString();
        if (value is not { Length: > 0 } || value.Length > maximum || value != value.Trim() || value.Any(char.IsControl))
            throw new InvalidDataException("Invalid declaration text");
        return value;
    }
    private static bool Optional(JsonElement item) => item.TryGetProperty("optional", out var value) && value.GetBoolean();
    private static void Fields(JsonElement element, params string[] allowed)
    {
        if (element.ValueKind != JsonValueKind.Object || element.EnumerateObject().Any(property => !allowed.Contains(property.Name, StringComparer.Ordinal)))
            throw new InvalidDataException("Unknown declaration field");
    }
    private static void RejectDuplicateProperties(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidDataException("Duplicate declaration field");
                RejectDuplicateProperties(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) RejectDuplicateProperties(item);
    }
}
