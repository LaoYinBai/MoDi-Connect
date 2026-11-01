using System.Net.Http.Headers;
using System.Text.Json;

namespace MoDi.Plugin.Hosting;

/// <summary>Untrusted resolved data only. Resolving NEVER downloads/executes the payload or invokes npm/Git/scripts.</summary>
public sealed record ResolvedPluginArtifact(PluginSource Source, string Version, string Platform, Uri DownloadUri, string Sha256)
{
    public VerifiedPluginPackage VerifyDownloadedBytes(ReadOnlyMemory<byte> bytes)
    {
        var package = VerifiedPluginPackage.Read(bytes, Sha256, Platform);
        if (package.Declaration.Manifest.Version != Version) throw new InvalidDataException("Artifact version differs from source metadata");
        return package;
    }
}

/// <summary>Dedicated public metadata client: no updater/PAT/cookie reuse, redirects, package manager or code loading.</summary>
public sealed partial class PluginSourceMetadataClient : IDisposable
{
    private readonly HttpClient _http;
    public PluginSourceMetadataClient(HttpMessageHandler? handler = null)
    {
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseDefaultCredentials = false })
        { Timeout = TimeSpan.FromSeconds(20) };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("MoDi.PluginMetadata");
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    }
    public async Task<ResolvedPluginArtifact> ResolveAsync(PluginSource source, string platform, CancellationToken cancellationToken)
    {
        if (source.Kind == PluginSourceKind.LocalFile) throw new InvalidDataException("Local import has no remote metadata endpoint");
        if (platform is not "windows-managed" and not "android-dex") throw new ArgumentException("Unsupported artifact platform");
        var endpoint = source.Kind == PluginSourceKind.GitHubRepository
            ? "https://api.github.com/repos/" + new Uri(source.Identity).AbsolutePath.Trim('/') + "/releases/latest"
            : "https://registry.npmjs.org/" + Uri.EscapeDataString(source.Identity[4..]) + "/latest";
        using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, MaxAge = TimeSpan.Zero };
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 1048576) throw new InvalidDataException("Metadata budget exceeded");
        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using var memory = new MemoryStream(); var buffer = new byte[8192];
        while (true)
        {
            var count = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false); if (count == 0) break;
            if (memory.Length + count > 1048576) throw new InvalidDataException("Metadata budget exceeded");
            memory.Write(buffer, 0, count);
        }
        return Parse(source, platform, memory.ToArray());
    }
    public static ResolvedPluginArtifact Parse(PluginSource source, string platform, ReadOnlyMemory<byte> bytes)
    {
        if (source.Kind == PluginSourceKind.LocalFile) throw new InvalidDataException("Local import is not remote provenance");
        if (bytes.Length is 0 or > 1048576 || platform is not "windows-managed" and not "android-dex") throw new InvalidDataException("Invalid metadata budget/platform");
        try
        {
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 16 });
            RejectDuplicates(document.RootElement);
            var root = document.RootElement;
            string version, url, hash;
            if (source.Kind == PluginSourceKind.GitHubRepository)
            {
                if (root.GetProperty("draft").GetBoolean()) throw new InvalidDataException("Draft is not an installable release");
                var tag = root.GetProperty("tag_name").GetString()!; version = tag.StartsWith('v') ? tag[1..] : tag;
                var assets = root.GetProperty("assets");
                if (assets.GetArrayLength() > 128) throw new InvalidDataException("Asset budget exceeded");
                var candidates = assets.EnumerateArray().Where(asset => asset.GetProperty("name").GetString() == $"modi-plugin-{platform}.zip").ToArray();
                if (candidates.Length != 1) throw new InvalidDataException("Missing/ambiguous platform plugin artifact");
                url = candidates[0].GetProperty("browser_download_url").GetString()!;
                var digest = candidates[0].GetProperty("digest").GetString()!;
                if (!digest.StartsWith("sha256:", StringComparison.Ordinal)) throw new InvalidDataException("Missing SHA256 artifact digest");
                hash = digest[7..];
            }
            else
            {
                if (root.GetProperty("name").GetString() != source.Identity[4..]) throw new InvalidDataException("Registry identity mismatch");
                version = root.GetProperty("version").GetString()!;
                var artifact = root.GetProperty("modiPlugin").GetProperty("artifacts").GetProperty(platform);
                url = artifact.GetProperty("url").GetString()!; hash = artifact.GetProperty("sha256").GetString()!;
                // scripts/dist.tarball are never executed or used to infer a native plugin artifact.
            }
            if (version is not { Length: > 0 and <= 128 } || !PluginPackageDeclaration.CanonicalVersion(version) ||
                hash is not { Length: 64 } || !hash.All(Uri.IsHexDigit) || url is not { Length: > 0 and <= 4096 } ||
                !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.IsLoopback)
                throw new InvalidDataException("Invalid artifact identity/address/hash");
            return new(source, version, platform, uri, hash.ToLowerInvariant());
        }
        catch (Exception error) when (error is JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException or NullReferenceException)
        { throw new InvalidDataException("Invalid source metadata", error); }
    }
    private static void RejectDuplicates(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var fields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            { if (!fields.Add(property.Name)) throw new InvalidDataException("Duplicate metadata field"); RejectDuplicates(property.Value); }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) RejectDuplicates(item);
    }
    public void Dispose() => _http.Dispose();
}
