using System.Reflection;

namespace MoDi.App.Contracts.Plugins;

/// <summary>SDK identity, independent of product version/build and architecture generation.</summary>
public static class PluginApiMetadata
{
    public static string Version { get; } = typeof(PluginApiMetadata).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Single(item => item.Key == "MoDiPluginApiVersion").Value ?? throw new InvalidOperationException("Missing SDK version metadata");
    public static int AbiEpoch { get; } = typeof(PluginApiMetadata).Assembly.GetName().Version!.Major;
}
