using Xunit;

namespace MoDi.Plugin.Hosting.Tests;

public sealed class PackageRiskApprovalTests
{
    [Fact]
    public void Rejected_structure_cannot_be_overridden_by_an_acknowledgement()
    {
        var rejected = new PackageRiskReview(new string('a', 64), "rules.1", "metadata", PackageRiskStatus.Rejected, ["invalid-entry"]);
        Assert.Throws<InvalidDataException>(() => PackageRiskApproval.Acknowledge(rejected));
    }
    [Fact]
    public void Exact_evidence_is_stable_but_changed_findings_invalidate_approval()
    {
        PackageRiskReview Review(string[] findings) => new(new string('a', 64), "rules.1", "metadata", PackageRiskStatus.RiskDetected, findings);
        var approval = PackageRiskApproval.Acknowledge(Review(["one", "two"]));
        approval.RequireBoundTo(Review(["two", "one"]));
        Assert.Throws<InvalidDataException>(() => approval.RequireBoundTo(Review(["one", "other"])));
    }
}
