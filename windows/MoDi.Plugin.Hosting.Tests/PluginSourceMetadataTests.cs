using System.Net;
using System.Text;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PluginSourceMetadataTests
{
    [Fact]
    public async Task GitHub_metadata_resolves_exact_platform_asset_without_download_or_authentication()
    {
        var handler = new MetadataHandler("""
            {"tag_name":"v0.2.0-beta.1","draft":false,"assets":[
              {"name":"modi-plugin-windows-managed.zip","browser_download_url":"https://github.com/community/plugin/releases/download/v0.2.0-beta.1/plugin.zip","digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"},
              {"name":"modi-plugin-android-dex.zip","browser_download_url":"https://example.org/android.zip","digest":"sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"}]}
            """);
        using var client = new PluginSourceMetadataClient(handler);
        var result = await client.ResolveAsync(PluginSource.Parse("https://github.com/community/plugin"), "windows-managed", CancellationToken.None);
        Assert.Equal("0.2.0-beta.1", result.Version);
        Assert.Equal(new string('a', 64), result.Sha256);
        Assert.Equal("https://api.github.com/repos/community/plugin/releases/latest", handler.Requested!.AbsoluteUri);
        Assert.False(handler.HadAuthorization); Assert.Equal(1, handler.Calls);
    }
    [Fact]
    public async Task Npm_metadata_only_uses_declared_artifact_and_never_executes_scripts()
    {
        var handler = new MetadataHandler("""
            {"name":"@community/plugin","version":"0.2.0","scripts":{"install":"must-never-run"},
             "modiPlugin":{"artifacts":{"windows-managed":{"url":"https://example.org/plugin.zip","sha256":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"}}}}
            """);
        using var client = new PluginSourceMetadataClient(handler);
        var result = await client.ResolveAsync(PluginSource.Parse("npm:@community/plugin"), "windows-managed", CancellationToken.None);
        Assert.Equal("0.2.0", result.Version); Assert.Equal("example.org", result.DownloadUri.Host);
        Assert.Contains("registry.npmjs.org", handler.Requested!.Host); Assert.Equal(1, handler.Calls);
    }
    [Theory]
    [InlineData("{\"tag_name\":\"v0.2.0\",\"draft\":true,\"assets\":[]}")]
    [InlineData("{\"tag_name\":\"v0.2.0\",\"draft\":false,\"assets\":[]}")]
    [InlineData("{\"tag_name\":\"v0.2.0\",\"tag_name\":\"v9.0.0\",\"assets\":[]}")]
    public async Task Draft_missing_or_ambiguous_metadata_does_not_guess_a_payload(string body)
    {
        using var client = new PluginSourceMetadataClient(new MetadataHandler(body));
        await Assert.ThrowsAnyAsync<Exception>(() => client.ResolveAsync(PluginSource.Parse("https://github.com/community/plugin"), "windows-managed", CancellationToken.None));
    }
    private sealed class MetadataHandler(string body) : HttpMessageHandler
    {
        public Uri? Requested; public bool HadAuthorization; public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requested = request.RequestUri; HadAuthorization = request.Headers.Authorization != null; Calls++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") });
        }
    }
}
