using MoDi.App.Contracts.Plugins;

namespace MoDi.App.Contracts.Tests.Plugins;

public sealed class SharedPluginVectorTests
{
    [Fact]
    public void Candidate_contracts_match_cross_platform_vectors()
    {
        var path = FindRootFile("scripts/architecture/nextcore2-plugin-vectors.tsv");
        var count = 0;
        foreach (var line in File.ReadLines(path).Where(line => !line.StartsWith('#') && line.Length > 0))
        {
            var fields = line.Split('\t');
            Assert.Equal(4, fields.Length);
            count++;
            switch (fields[0])
            {
                case "identity":
                case "identityEscaped":
                    var value = fields[1].Replace("\\n", "\n").Replace("\\r", "\r").Replace("\\t", "\t");
                    Assert.Equal(fields[3] == "valid", PluginId.TryParse(value, out _));
                    Assert.Equal(fields[3] == "valid", TransportProviderId.TryParse(value, out _));
                    Assert.Equal(fields[3] == "valid", CapabilityId.TryParse(value, out _));
                    break;
                case "generation":
                    if (fields[3] == "valid") Assert.Equal(long.Parse(fields[1]), ExecutionGeneration.From(long.Parse(fields[1])).Value);
                    else Assert.Throws<ArgumentOutOfRangeException>(() => ExecutionGeneration.From(long.Parse(fields[1])));
                    break;
                case "deployment":
                    var remote = fields[2] == "None" ? Array.Empty<RemoteCapabilityRequirement>() :
                        new[] { new RemoteCapabilityRequirement(CapabilityId.Parse("community.echo"), "*",
                            fields[2] == "Companion" ? PluginId.Parse("community.companion") : null) };
                    var manifest = new PluginManifest
                    {
                        Id = PluginId.Parse("community.echo"), Publisher = "community.author", Version = "0.1.0",
                        ApiRange = "*", Roles = [PluginRole.Business],
                        Deployment = Enum.Parse<PluginDeployment>(fields[1]), RemoteRequirements = remote,
                    };
                    Assert.Equal(fields[3] == "valid" ? [] : new[] { Enum.Parse<ManifestIssue>(fields[3]) },
                        PluginManifestValidator.CheckShape(manifest));
                    break;
                default: throw new InvalidDataException("Unknown shared vector category");
            }
        }
        Assert.True(count >= 18);
    }

    private static string FindRootFile(string relative)
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory != null; directory = directory.Parent)
        {
            var candidate = Path.Combine(directory.FullName, relative);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException(relative);
    }
}
