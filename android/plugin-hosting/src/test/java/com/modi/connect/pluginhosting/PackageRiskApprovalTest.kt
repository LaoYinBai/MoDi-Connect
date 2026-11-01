package com.modi.connect.pluginhosting

import org.junit.Assert.*
import org.junit.Test

class PackageRiskApprovalTest {
    @Test fun `rejected evidence cannot be approved`() {
        val review = review(PackageRiskStatus.Rejected, listOf("invalid-entry"))
        assertTrue(runCatching { PackageRiskApproval.acknowledge(review) }.isFailure)
    }
    @Test fun `approval is stable for reordered findings but invalid for changed evidence`() {
        val approved = PackageRiskApproval.acknowledge(review(PackageRiskStatus.RiskDetected, listOf("one", "two")))
        approved.requireBoundTo(review(PackageRiskStatus.RiskDetected, listOf("two", "one")))
        assertTrue(runCatching { approved.requireBoundTo(review(PackageRiskStatus.RiskDetected, listOf("other", "one"))) }.isFailure)
        assertTrue(runCatching { approved.requireBoundTo(review(PackageRiskStatus.Incomplete, listOf("one", "two"))) }.isFailure)
    }
    private fun review(status: PackageRiskStatus, findings: List<String>) =
        PackageRiskReview("a".repeat(64), "rules.1", "metadata", status, findings)
}
