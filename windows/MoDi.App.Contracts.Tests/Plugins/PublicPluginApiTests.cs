using System.Reflection;
using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class PublicPluginApiTests
{
    private static Type[] CandidateTypes => typeof(IPlugin).Assembly.GetExportedTypes()
        .Where(type => type.Namespace is "MoDi.App.Contracts.Plugins" or "MoDi.App.Contracts.Channels" or
            "MoDi.App.Contracts.Transports" or "MoDi.App.Contracts.Peers" or "MoDi.App.Contracts.Sessions" or
            "MoDi.App.Contracts.Protocols" or "MoDi.App.Contracts.Trust").ToArray();

    [Fact]
    public void Public_signatures_do_not_leak_platform_or_closed_legacy_transport_types()
    {
        foreach (var type in CandidateTypes)
        {
            if (type.IsInterface) Assert.StartsWith("I", type.Name);
            var members = type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
            foreach (var member in members)
            {
                Check(member.ReturnType);
                foreach (var parameter in member.GetParameters()) Check(parameter.ParameterType);
            }
        }
    }

    [Fact]
    public void Public_manifest_cannot_self_promote_to_protected_host_composition()
    {
        Assert.DoesNotContain(typeof(PluginManifest).GetProperties(), property =>
            property.Name is "Required" or "Protected" or "Trusted" or "IsCore");
    }

    [Fact]
    public void Candidate_api_matches_explicit_metadata_baseline()
    {
        var text = string.Join('\n', CandidateTypes.OrderBy(type => type.FullName, StringComparer.Ordinal)
            .SelectMany(type => new[] { type.FullName! }.Concat(
                type.GetMembers(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly)
                    .Where(member => member is MethodBase or PropertyInfo or FieldInfo or EventInfo)
                    .Select(member => "  " + member.MemberType + " " + member)
                    .Order(StringComparer.Ordinal)))) + "\n";
        var root = FindRoot();
        var path = Path.Combine(root, "scripts/architecture/nextcore2-windows-api.txt");
        if (Environment.GetEnvironmentVariable("MODI_WRITE_CANDIDATE_API") == "1") File.WriteAllText(path, text);
        Assert.True(File.Exists(path), "Candidate API baseline must be explicitly generated and reviewed.");
        Assert.Equal(File.ReadAllText(path).Replace("\r\n", "\n"), text);
    }

    private static void Check(Type type)
    {
        var name = type.FullName ?? type.Name;
        Assert.DoesNotContain("Avalonia", name);
        Assert.DoesNotContain("Windows.Devices", name);
        Assert.DoesNotContain("System.Net.Sockets", name);
        Assert.DoesNotContain("MoDi.Desktop", name);
        Assert.DoesNotContain("MoDi.Presentation", name);
        Assert.NotEqual("MoDi.App.Contracts.Connectivity.TransportKind", name);
        Assert.NotEqual("MoDi.App.Contracts.Connectivity.ChannelKind", name);
        if (type.HasElementType) Check(type.GetElementType()!);
        foreach (var argument in type.GetGenericArguments()) Check(argument);
    }

    private static string FindRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
            if (File.Exists(Path.Combine(directory.FullName, "version.json"))) return directory.FullName;
        throw new DirectoryNotFoundException("Repository root not found");
    }
}
