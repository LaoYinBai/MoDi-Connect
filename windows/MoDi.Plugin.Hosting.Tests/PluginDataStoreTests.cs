using MoDi.App.Contracts.Plugins;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PluginDataStoreTests
{
    [Fact]
    public async Task Separate_owners_persist_private_bytes_and_returns_are_detached()
    {
        using var temp = new PackageFixture();
        IPluginDataStore first = new FilePluginDataStore(Path.Combine(temp.Root, "first"));
        IPluginDataStore second = new FilePluginDataStore(Path.Combine(temp.Root, "second"));
        var bytes = new byte[] { 1, 2, 3 }; await first.WriteAsync("SETTINGS.JSON", bytes, CancellationToken.None);
        bytes[0] = 9; var read = await first.ReadAsync("settings.json", CancellationToken.None); Assert.Equal(1, read![0]);
        read[0] = 8; Assert.Equal(1, (await first.ReadAsync("settings.json", CancellationToken.None))![0]);
        Assert.Null(await second.ReadAsync("settings.json", CancellationToken.None));
        IPluginDataStore reopened = new FilePluginDataStore(Path.Combine(temp.Root, "first"));
        Assert.Equal(new byte[] { 1, 2, 3 }, await reopened.ReadAsync("settings.json", CancellationToken.None));
        await second.DeleteAsync("settings.json", CancellationToken.None);
        Assert.NotNull(await reopened.ReadAsync("settings.json", CancellationToken.None));
    }
    [Theory]
    [InlineData("../escape")]
    [InlineData("sub/key")]
    [InlineData("C:\\escape")]
    [InlineData(".pending-00000000000000000000000000000000")]
    [InlineData("CON.txt")]
    [InlineData("trailing.")]
    public async Task Nonportable_keys_cannot_escape_or_touch_host_internal_files(string key)
    {
        using var temp = new PackageFixture(); IPluginDataStore store = new FilePluginDataStore(Path.Combine(temp.Root, "data"));
        await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync(key, new byte[] { 1 }, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(temp.Root, "*", SearchOption.AllDirectories));
    }
    [Fact]
    public async Task Canceled_or_oversized_write_preserves_previous_value_and_quota_is_per_owner()
    {
        using var temp = new PackageFixture(); IPluginDataStore store = new FilePluginDataStore(Path.Combine(temp.Root, "data"));
        await store.WriteAsync("state", new byte[] { 42 }, CancellationToken.None);
        using var canceled = new CancellationTokenSource(); canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => store.WriteAsync("state", new byte[] { 0 }, canceled.Token));
        await Assert.ThrowsAnyAsync<Exception>(() => store.WriteAsync("state", new byte[1048577], CancellationToken.None));
        Assert.Equal(new byte[] { 42 }, await store.ReadAsync("state", CancellationToken.None));
        await store.DeleteAsync("state", CancellationToken.None); Assert.Null(await store.ReadAsync("state", CancellationToken.None));
        for (var i = 0; i < 8; i++) await store.WriteAsync("large" + i, new byte[1048576], CancellationToken.None);
        await Assert.ThrowsAsync<IOException>(() => store.WriteAsync("extra", new byte[1048576], CancellationToken.None));
        IPluginDataStore other = new FilePluginDataStore(Path.Combine(temp.Root, "other"));
        await other.WriteAsync("extra", new byte[] { 7 }, CancellationToken.None);
        Assert.Equal(new byte[] { 7 }, await other.ReadAsync("extra", CancellationToken.None));
    }
}
