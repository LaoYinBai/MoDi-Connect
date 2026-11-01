using System.Net;
using System.Net.Http.Headers;

namespace MoDi.Plugin.Hosting;

public sealed partial class PluginSourceMetadataClient
{
    /// <summary>Public source data only. No credentials, cookies, package managers, code execution or source-authenticity assertion.
    /// HTTPS redirects are followed explicitly with a fixed budget; every returned archive must match metadata and manifest.</summary>
    public async Task<VerifiedPluginPackage> DownloadAsync(ResolvedPluginArtifact artifact, CancellationToken cancellationToken, int remainingBudget = 134217728)
    {
        var maximum = artifact.Platform switch { "windows-managed" => 134217728, "android-dex" => 67108864,
            _ => throw new InvalidDataException("Unsupported artifact platform") };
        if (remainingBudget <= 0) throw new InvalidDataException("No pending archive budget remains");
        maximum = Math.Min(maximum, remainingBudget);
        if (artifact.Source.Kind == PluginSourceKind.LocalFile) throw new InvalidDataException("Local source cannot download remote code");
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        lifetime.CancelAfter(TimeSpan.FromMinutes(2));
        var token = lifetime.Token; var address = artifact.DownloadUri;
        for (var redirects = 0; ; redirects++)
        {
            RequireDownloadAddress(address);
            using var request = new HttpRequestMessage(HttpMethod.Get, address);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or HttpStatusCode.SeeOther or
                HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
            {
                if (redirects >= 5 || response.Headers.Location == null) throw new InvalidDataException("Artifact redirect budget/location invalid");
                address = new Uri(address, response.Headers.Location); continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > maximum) throw new InvalidDataException("Archive budget exceeded");
            await using var input = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
            using var memory = new MemoryStream(); var buffer = new byte[81920];
            while (true)
            {
                var count = await input.ReadAsync(buffer, token).ConfigureAwait(false); if (count == 0) break;
                if (memory.Length + count > maximum) throw new InvalidDataException("Archive budget exceeded");
                memory.Write(buffer, 0, count);
            }
            token.ThrowIfCancellationRequested();
            return artifact.VerifyDownloadedBytes(memory.ToArray());
        }
    }
    private static void RequireDownloadAddress(Uri address)
    {
        if (!address.IsAbsoluteUri || address.Scheme != "https" || address.UserInfo.Length != 0 ||
            address.Fragment.Length != 0 || address.IsLoopback || address.AbsoluteUri.Length > 4096)
            throw new InvalidDataException("Only bounded HTTPS artifact addresses without local credentials are accepted");
    }
}
