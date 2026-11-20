using System.Text.Json.Serialization;

namespace MoDi.State;

/// <summary>The local domain's first authority anchor. This record contains no secret or live permissions.</summary>
public sealed record StoredTrustDomain(
    [property: JsonRequired] Guid Id,
    [property: JsonRequired] string AuthorityPeer,
    [property: JsonRequired] string PublicKey,
    [property: JsonRequired] long RootRevision)
{
    internal bool IsValid(string devicePeer) => Id != Guid.Empty && RootRevision == 1 &&
        AuthorityPeer != devicePeer && IsKey(AuthorityPeer) && IsKey(PublicKey);

    private static bool IsKey(string? value) => value?.Length == 64 &&
        value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') && value.Any(c => c != '0');
}
