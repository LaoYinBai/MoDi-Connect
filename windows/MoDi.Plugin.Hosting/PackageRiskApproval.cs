using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MoDi.Plugin.Hosting;

/// <summary>Trusted-host acknowledgement of exact evidence. Not a publisher certificate, sandbox or SDK permission.
/// Production UI confirmation must additionally bind this receipt to its one installation transaction.</summary>
public sealed class PackageRiskApproval
{
    private PackageRiskApproval(string fingerprint) => Fingerprint = fingerprint;
    public string Fingerprint { get; }
    public static PackageRiskApproval Acknowledge(PackageRiskReview review)
    {
        ArgumentNullException.ThrowIfNull(review);
        if (review.Status == PackageRiskStatus.Rejected) throw new InvalidDataException("Rejected package evidence cannot be overridden");
        return new(Identify(review));
    }
    public void RequireBoundTo(PackageRiskReview review)
    {
        if (review.Status == PackageRiskStatus.Rejected || Fingerprint != Identify(review))
            throw new InvalidDataException("Approval does not describe the current exact package review");
    }
    private static string Identify(PackageRiskReview review)
    {
        using var stream = new MemoryStream(); Span<byte> length = stackalloc byte[4];
        foreach (var field in new[] { review.PackageSha256, review.RuleVersion, review.Coverage, review.Status.ToString() }
            .Concat(review.Findings.OrderBy(value => value, StringComparer.Ordinal)))
        {
            var bytes = Encoding.UTF8.GetBytes(field);
            BinaryPrimitives.WriteInt32BigEndian(length, bytes.Length); stream.Write(length); stream.Write(bytes);
        }
        return Convert.ToHexString(SHA256.HashData(stream.ToArray())).ToLowerInvariant();
    }
}
