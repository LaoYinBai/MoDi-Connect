using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PluginInventoryStoreTests
{
    [Fact]
    public void Atomic_journal_replacement_preserves_a_cooperating_readers_old_snapshot()
    {
        using var fixture = new PackageFixture(); var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var record = new PluginInstallOperation(1, "community.test", null, new string('a', 64), PluginInstallStage.Prepared);
        store.WriteOperation(record);
        var path = Path.Combine(fixture.Root, "selected/community.test.operation.json");
        using var old = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        store.WriteOperation(record with { Stage = PluginInstallStage.ActivationFailed });
        Assert.Equal(PluginInstallStage.Prepared, JsonSerializer.Deserialize<PluginInstallOperation>(old)!.Stage);
        Assert.Equal(PluginInstallStage.ActivationFailed, store.ReadOperation(PluginId.Parse(record.Id))!.Stage);
    }
    [Fact]
    public async Task Concurrent_snapshot_reads_and_atomic_replacements_remain_valid()
    {
        using var fixture = new PackageFixture(); var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var record = new PluginInstallOperation(1, "community.test", null, new string('a', 64), PluginInstallStage.Prepared);
        store.WriteOperation(record); using var start = new Barrier(2);
        var reader = Task.Run(() => {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(5)));
            for (var i = 0; i < 512; i++) Assert.Equal(record.Id, store.ReadOperation(PluginId.Parse(record.Id))!.Id);
        });
        var writer = Task.Run(() => {
            Assert.True(start.SignalAndWait(TimeSpan.FromSeconds(5)));
            for (var i = 0; i < 512; i++) store.WriteOperation(record);
        });
        await Task.WhenAll(reader, writer).WaitAsync(TimeSpan.FromSeconds(20));
    }
    [Fact]
    public void Uninstall_keeps_data_owner_binding_and_does_not_allow_a_new_publisher_to_take_it()
    {
        using var fixture = new PackageFixture();
        var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var first = store.Prepare(Package(), Source); store.CommitSelection(first, null);
        var data = store.DataDirectory(first.Package.Declaration.Manifest.Id);
        File.WriteAllText(Path.Combine(data, "private.json"), "retained");
        store.RemoveSelection(first.Package.Declaration.Manifest.Id, first.Package.Sha256);
        Assert.Throws<InvalidDataException>(() => store.Prepare(Package("0.2.0", "other.publisher"), Source));
        Assert.Equal("retained", File.ReadAllText(Path.Combine(data, "private.json")));
    }
    private static PluginSource Source => PluginSource.Parse("https://github.com/community/plugin");

    [Fact]
    public void Prepared_inventory_does_not_change_selection_and_reopen_validates_exact_bytes()
    {
        using var fixture = new PackageFixture();
        var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var package = Package();
        var prepared = store.Prepare(package, Source);
        Assert.Null(store.ReadSelection(package.Declaration.Manifest.Id));
        Assert.Contains("0.1.0", prepared.InventoryDirectory);
        store.CommitSelection(prepared, expectedPreviousHash: null);
        var reopened = new PluginInventoryStore(fixture.Root, "windows-managed").ReadSelectedPackage(package.Declaration.Manifest.Id);
        Assert.Equal(package.Sha256, reopened!.Package.Sha256);
        Assert.True(Directory.Exists(store.DataDirectory(package.Declaration.Manifest.Id)));
    }

    [Fact]
    public void Interrupted_preparation_and_stale_commit_keep_previous_selection()
    {
        using var fixture = new PackageFixture();
        var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var old = store.Prepare(Package(), Source); store.CommitSelection(old, null);
        var next = store.Prepare(Package("0.2.0"), Source);
        var recovered = new PluginInventoryStore(fixture.Root, "windows-managed");
        Assert.Equal(old.Package.Sha256, recovered.ReadSelection(old.Package.Declaration.Manifest.Id)!.PackageSha256);
        Assert.Throws<InvalidOperationException>(() => recovered.CommitSelection(next, null));
        recovered.CommitSelection(next, old.Package.Sha256);
        Assert.Equal(next.Package.Sha256, recovered.ReadSelectedPackage(old.Package.Declaration.Manifest.Id)!.Package.Sha256);
    }

    [Fact]
    public void Same_id_different_source_or_publisher_cannot_replace_selection()
    {
        using var fixture = new PackageFixture();
        var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var old = store.Prepare(Package(), Source); store.CommitSelection(old, null);
        Assert.Throws<InvalidDataException>(() => store.Prepare(Package("0.2.0"), PluginSource.Parse("https://github.com/other/plugin")));
        Assert.Throws<InvalidDataException>(() => store.Prepare(Package("0.2.0", publisher: "other.publisher"), Source));
        Assert.Equal(old.Package.Sha256, store.ReadSelection(old.Package.Declaration.Manifest.Id)!.PackageSha256);
    }

    [Fact]
    public void Changed_inventory_or_wrong_package_hash_cannot_be_loaded()
    {
        using var fixture = new PackageFixture();
        var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var old = store.Prepare(Package(), Source); store.CommitSelection(old, null);
        File.AppendAllText(Path.Combine(old.InventoryDirectory, "package.zip"), "changed");
        Assert.Throws<InvalidDataException>(() => store.ReadSelectedPackage(old.Package.Declaration.Manifest.Id));
        var zip = Zip("0.1.0");
        Assert.Throws<InvalidDataException>(() => VerifiedPluginPackage.Read(zip, new string('0', 64), "windows-managed"));
    }

    [Theory]
    [InlineData("../escape.json")]
    [InlineData("extra.ps1")]
    [InlineData("value.json")]
    public void Extra_traversing_or_duplicate_archive_entries_are_rejected(string extra)
    {
        var bytes = Zip("0.1.0", extra: extra);
        Assert.Throws<InvalidDataException>(() => VerifiedPluginPackage.Read(bytes, Hash(bytes), "windows-managed"));
    }

    [Fact]
    public void Corrupt_selection_is_diagnostic_not_silently_empty()
    {
        using var fixture = new PackageFixture();
        var store = new PluginInventoryStore(fixture.Root, "windows-managed");
        var package = store.Prepare(Package(), Source); store.CommitSelection(package, null);
        File.WriteAllText(Path.Combine(fixture.Root, "selected", "community.test.json"), "{broken");
        Assert.Throws<InvalidDataException>(() => store.ReadSelection(package.Package.Declaration.Manifest.Id));
    }

    internal static VerifiedPluginPackage Package(string version = "0.1.0", string publisher = "community.publisher")
    {
        var bytes = Zip(version, publisher);
        return VerifiedPluginPackage.Read(bytes, Hash(bytes), "windows-managed");
    }
    internal static byte[] Zip(string version, string publisher = "community.publisher", string? extra = null)
    {
        var payload = Encoding.UTF8.GetBytes("{\"value\":42}");
        var manifest = JsonSerializer.SerializeToUtf8Bytes(new
        {
            schemaVersion = 1, id = "community.test", publisher, version, apiRange = "*", platform = "windows-managed",
            roles = new[] { "business" }, deployment = "single-end", entry = new { assembly = "Test.Local", type = "Test.Local.Plugin" },
            files = new[] { new { path = "value.json", size = payload.Length, sha256 = Hash(payload) } },
        });
        using var memory = new MemoryStream();
        using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
        {
            using (var entry = zip.CreateEntry("plugin.json").Open()) entry.Write(manifest);
            using (var entry = zip.CreateEntry("value.json").Open()) entry.Write(payload);
            if (extra != null) using (var entry = zip.CreateEntry(extra).Open()) entry.Write(payload);
        }
        return memory.ToArray();
    }
    internal static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
}
