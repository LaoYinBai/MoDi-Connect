using System.Text;
using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PackageAdmissionTests
{
    [Fact]
    public void Local_import_has_an_honest_origin_without_a_file_path_or_forged_repository()
    {
        var source = PluginSource.Parse("local:import");
        Assert.Equal(PluginSourceKind.LocalFile, source.Kind);
        Assert.Equal("local:import", source.Identity);
        Assert.Throws<InvalidDataException>(() => PluginSource.Parse("local:import/../../payload"));
    }
    [Fact]
    public void Shared_source_vectors_match_android_binding_rules()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "scripts/architecture/nextcore2-package-source-vectors.tsv")))
            directory = directory.Parent;
        Assert.NotNull(directory);
        var vectors = File.ReadAllLines(Path.Combine(directory.FullName, "scripts/architecture/nextcore2-package-source-vectors.tsv"))
            .Where(line => !line.StartsWith('#') && line.Length > 0).ToArray();
        Assert.Equal(18, vectors.Length);
        foreach (var line in vectors)
        {
            var fields = line.Split('\t');
            if (fields[0] == "reject") Assert.Throws<InvalidDataException>(() => PluginSource.Parse(fields[1]));
            else
            {
                var source = PluginSource.Parse(fields[1]);
                Assert.Equal(fields[2], source.Kind.ToString()); Assert.Equal(fields[3], source.Identity);
            }
        }
    }
    private static byte[] Manifest(string extra = "", string version = "0.1.0") => Encoding.UTF8.GetBytes($$"""
        {"schemaVersion":1,"id":"community.test","publisher":"community.publisher","version":"{{version}}",
         "apiRange":"*","platform":"windows-managed","roles":["business"],"deployment":"single-end",
         "entry":{"assembly":"MoDi.Probe.Local","type":"MoDi.Probe.Local.LocalProbePlugin"},
         "files":[{"path":"MoDi.Probe.Local.dll","size":100,"sha256":"{{new string('a',64)}}"}]{{extra}}}
        """);

    [Fact]
    public void Static_parse_does_not_construct_or_load_entry_code()
    {
        var parsed = PluginPackageDeclaration.Parse(Manifest());
        Assert.Equal("community.test", parsed.Manifest.Id.Value);
        Assert.Equal("MoDi.Probe.Local.LocalProbePlugin", parsed.EntryType);
        Assert.Single(parsed.Files);
        Assert.Empty(parsed.Manifest.RemoteRequirements);
    }

    [Theory]
    [InlineData(",\"schemaVersion\":1")]
    [InlineData(",\"install\":\"run-command\"")]
    [InlineData(",\"entry\":{\"assembly\":\"changed\",\"type\":\"Changed\"}")]
    [InlineData(",\"\\u0069d\":\"other.id\"")]
    public void Duplicate_or_unknown_fields_cannot_change_reviewed_meaning(string extra) =>
        Assert.Throws<InvalidDataException>(() => PluginPackageDeclaration.Parse(Manifest(extra)));

    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("D:/absolute.dll")]
    [InlineData("nested\\escape.dll")]
    [InlineData("x.dll:stream")]
    [InlineData("plugin.ps1")]
    [InlineData("CON.dll")]
    [InlineData("folder./x.dll")]
    public void Unportable_or_executable_script_paths_are_rejected(string path) =>
        Assert.Throws<InvalidDataException>(() => PluginPackageDeclaration.Parse(Encoding.UTF8.GetBytes(
            Encoding.UTF8.GetString(Manifest()).Replace("MoDi.Probe.Local.dll", path.Replace("\\", "\\\\")))));

    [Fact]
    public void Source_and_publisher_binding_prevents_silent_identity_takeover()
    {
        var package = PluginPackageDeclaration.Parse(Manifest());
        var original = PluginSource.Parse("https://github.com/example/plugin");
        var binding = new InstalledPluginBinding(package.Manifest.Id, package.Manifest.Publisher, original);
        binding.ValidateReplacement(package, PluginSource.Parse("https://github.com/Example/Plugin/"));
        Assert.Throws<InvalidDataException>(() => binding.ValidateReplacement(package, PluginSource.Parse("https://github.com/other/plugin")));
        var otherPublisher = PluginPackageDeclaration.Parse(Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Manifest())
            .Replace("community.publisher", "other.publisher")));
        Assert.Throws<InvalidDataException>(() => binding.ValidateReplacement(otherPublisher, original));
    }

    [Theory]
    [InlineData("https://user:secret@github.com/example/plugin")]
    [InlineData("https://github.com/example/plugin?access_token=hidden")]
    [InlineData("http://github.com/example/plugin")]
    [InlineData("https://github.com/example/plugin/tree/main")]
    [InlineData("https://github.com/a/../example/plugin")]
    [InlineData("https://github.com/example\\plugin")]
    public void Source_binding_rejects_credentials_queries_and_ambiguous_paths(string source) =>
        Assert.Throws<InvalidDataException>(() => PluginSource.Parse(source));

    [Fact]
    public void Malformed_utf8_or_multiple_roots_cannot_change_reviewed_meaning()
    {
        Assert.Throws<InvalidDataException>(() => PluginPackageDeclaration.Parse(Manifest().Concat(Manifest()).ToArray()));
        Assert.Throws<InvalidDataException>(() => PluginPackageDeclaration.Parse(new byte[] { 0xc3, 0x28 }));
    }

    [Fact]
    public void Known_rules_pass_is_hash_bound_and_never_cancels_isolation()
    {
        var hash = new string('a', 64);
        var review = new PackageRiskReview(hash, "rules.1", "static-managed-metadata", PackageRiskStatus.NoKnownRisk, []);
        review.RequireBoundTo(hash);
        Assert.True(review.RequiresInstallationIsolation);
        Assert.True(review.RequiresOwnedResources);
        Assert.False(review.ProvesMaliciousCodeIsolation);
        Assert.Throws<InvalidDataException>(() => review.RequireBoundTo(new string('b', 64)));
        Assert.True(new PackageRiskReview(hash, "rules.1", "static-only", PackageRiskStatus.Incomplete, []).RequiresInstallationIsolation);
    }

    [Theory]
    [InlineData("1.0.0-alpha.1+source.7")]
    [InlineData("1.0.0-beta.10")]
    public void Plugin_identity_accepts_generic_semver_not_only_app_release_suffixes(string version) =>
        Assert.Equal(version, PluginPackageDeclaration.Parse(Manifest(version: version)).Manifest.Version);

    [Theory]
    [InlineData("v1.0.0")]
    [InlineData("1.0.0\n")]
    [InlineData("1.0.0-01")]
    [InlineData("1.00.0")]
    public void Noncanonical_package_version_cannot_be_used_as_inventory_path(string version) =>
        Assert.ThrowsAny<Exception>(() => PluginPackageDeclaration.Parse(Manifest(version: version.Replace("\n", "\\n"))));

    [Theory]
    [InlineData("data-pipeline", PluginRole.DataPipeline)]
    [InlineData("policy", PluginRole.Policy)]
    [InlineData("external-bridge", PluginRole.ExternalBridge)]
    public void Reserved_role_slots_parse_statically_while_remaining_fail_closed_in_admission_and_runtime(string roleText, PluginRole expected)
    {
        var json = Encoding.UTF8.GetString(Manifest()).Replace("\"roles\":[\"business\"]", $"\"roles\":[\"{roleText}\"]");
        var parsed = PluginPackageDeclaration.Parse(Encoding.UTF8.GetBytes(json));
        Assert.Equal([expected], parsed.Manifest.Roles);
        var admission = new PluginAdmissionPolicy("0.1.30", [], [], [], []);
        Assert.Contains(PluginAdmissionIssue.UnsupportedRole, admission.Check(parsed.Manifest));
    }
}
