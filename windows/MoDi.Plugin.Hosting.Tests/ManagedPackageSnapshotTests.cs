using System.Security.Cryptography;
using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class ManagedPackageSnapshotTests
{
    [Fact]
    public void Capture_rejects_tampering_before_any_assembly_execution()
    {
        using var package = new PackageFixture();
        var path = package.CopyAssembly(typeof(Uri).Assembly.Location);
        var claim = package.Claim(path);
        File.AppendAllText(path, "tampered");
        Assert.Throws<InvalidDataException>(() => ManagedPackageSnapshot.Capture(package.Root, [claim]));
    }

    [Fact]
    public void Duplicate_sdk_is_rejected_by_assembly_identity_even_under_a_different_filename()
    {
        using var package = new PackageFixture();
        var path = package.CopyAssembly(typeof(IPlugin).Assembly.Location, "hidden.dll");
        Assert.Throws<InvalidDataException>(() => ManagedPackageSnapshot.Capture(package.Root, [package.Claim(path)]));
    }

    [Theory]
    [InlineData("../escape.dll")]
    [InlineData("D:/absolute.dll")]
    [InlineData("sub\\escape.dll")]
    [InlineData("test.dll:stream")]
    public void Escaping_or_ambiguous_path_is_rejected(string path)
    {
        using var package = new PackageFixture();
        Assert.Throws<InvalidDataException>(() => ManagedPackageSnapshot.Capture(package.Root,
            [new PackageFileClaim(path, 1, new string('a', 64))]));
    }

    [Fact]
    public void Unlisted_files_and_non_managed_libraries_cannot_enter_snapshot()
    {
        using var package = new PackageFixture();
        var assembly = package.CopyAssembly(typeof(Uri).Assembly.Location);
        File.WriteAllText(Path.Combine(package.Root, "unlisted.json"), "{}");
        Assert.Throws<InvalidDataException>(() => ManagedPackageSnapshot.Capture(package.Root, [package.Claim(assembly)]));
        var invalid = Path.Combine(package.Root, "invalid.dll");
        File.WriteAllText(invalid, "not a managed assembly");
        Assert.Throws<InvalidDataException>(() => ManagedPackageSnapshot.Capture(package.Root,
            [package.Claim(assembly), package.Claim(invalid), package.Claim(Path.Combine(package.Root, "unlisted.json"))]));
    }

    [Fact]
    public void Capture_uses_verified_bytes_after_inventory_file_changes()
    {
        using var package = new PackageFixture();
        var path = package.CopyAssembly(typeof(Uri).Assembly.Location);
        var snapshot = ManagedPackageSnapshot.Capture(package.Root, [package.Claim(path)]);
        File.WriteAllText(path, "changed after capture");
        Assert.Contains(typeof(Uri).Assembly.GetName().Name!, snapshot.AssemblyNames);
    }
}

internal sealed class PackageFixture : IDisposable
{
    internal string Root { get; } = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "modi-nc2-package-" + Guid.NewGuid().ToString("N")));
    internal PackageFixture() => Directory.CreateDirectory(Root);
    internal string CopyAssembly(string source, string? name = null)
    {
        var target = Path.Combine(Root, name ?? Path.GetFileName(source));
        File.Copy(source, target);
        return target;
    }
    internal PackageFileClaim Claim(string path) => new(Path.GetRelativePath(Root, path).Replace('\\', '/'),
        new FileInfo(path).Length, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
    public void Dispose()
    {
        if (!Path.GetDirectoryName(Root)!.Equals(Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Fixture root escaped task temp parent");
        Directory.Delete(Root, recursive: true);
    }
}
