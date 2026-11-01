using System.Net;
using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PluginArtifactDownloadTests
{
    [Fact]
    public async Task Https_redirect_keeps_requests_credential_free_and_verifies_exact_package()
    {
        var bytes = PluginInventoryStoreTests.Zip("0.2.0"); var requested = new List<string>();
        using var client = new PluginSourceMetadataClient(new Handler(request => {
            requested.Add(request.RequestUri!.Host);
            Assert.Null(request.Headers.Authorization); Assert.False(request.Headers.Contains("Cookie"));
            if (requested.Count == 1) return Redirect("https://cdn.example.org/package.zip");
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }));
        var package = await client.DownloadAsync(Artifact(bytes), CancellationToken.None);
        Assert.Equal("0.2.0", package.Declaration.Manifest.Version);
        Assert.Equal(new[] { "example.org", "cdn.example.org" }, requested);
    }
    [Theory]
    [InlineData("http://cdn.example.org/package.zip")]
    [InlineData("https://user:secret@example.org/package.zip")]
    [InlineData("https://127.0.0.1/package.zip")]
    public async Task Invalid_redirect_is_rejected_before_requesting_it(string location)
    {
        var calls = 0; var bytes = PluginInventoryStoreTests.Zip("0.2.0");
        using var client = new PluginSourceMetadataClient(new Handler(_ => { calls++; return Redirect(location); }));
        await Assert.ThrowsAnyAsync<Exception>(() => client.DownloadAsync(Artifact(bytes), CancellationToken.None));
        Assert.Equal(1, calls);
    }
    [Fact]
    public async Task Redirect_loops_and_oversize_headers_are_bounded()
    {
        var bytes = PluginInventoryStoreTests.Zip("0.2.0"); var calls = 0;
        using var client = new PluginSourceMetadataClient(new Handler(_ => { calls++; return Redirect("https://example.org/loop"); }));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Artifact(bytes), CancellationToken.None));
        Assert.InRange(calls, 1, 6);
        using var oversized = new PluginSourceMetadataClient(new Handler(_ => {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
            response.Content.Headers.ContentLength = 134217729; return response;
        }));
        await Assert.ThrowsAsync<InvalidDataException>(() => oversized.DownloadAsync(Artifact(bytes), CancellationToken.None));
    }
    [Fact]
    public async Task Hash_or_version_mismatch_cannot_become_an_installable_package()
    {
        var bytes = PluginInventoryStoreTests.Zip("0.2.0");
        using var client = new PluginSourceMetadataClient(new Handler(_ => new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) }));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Artifact(bytes) with { Sha256 = new string('0', 64) }, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidDataException>(() => client.DownloadAsync(Artifact(bytes) with { Version = "0.3.0" }, CancellationToken.None));
    }
    private static ResolvedPluginArtifact Artifact(byte[] bytes) => new(PluginSource.Parse("npm:example-plugin"), "0.2.0", "windows-managed",
        new Uri("https://example.org/package.zip"), PluginInventoryStoreTests.Hash(bytes));
    private static HttpResponseMessage Redirect(string location) {
        var response = new HttpResponseMessage(HttpStatusCode.Redirect); response.Headers.Location = new Uri(location); return response;
    }
    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(respond(request));
    }
}
