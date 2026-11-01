package com.modi.connect.pluginhosting

import java.io.ByteArrayOutputStream
import java.io.DataOutputStream
import java.security.MessageDigest

/** Trusted host acknowledgement, not publisher authentication or an isolation waiver.
 * Production confirmation must also bind it to one exact installation transaction. */
class PackageRiskApproval private constructor(val fingerprint: String) {
    fun requireBoundTo(review: PackageRiskReview) {
        require(review.status != PackageRiskStatus.Rejected && fingerprint == identify(review)) {
            "Approval does not describe the current exact review"
        }
    }
    companion object {
        fun acknowledge(review: PackageRiskReview): PackageRiskApproval {
            require(review.status != PackageRiskStatus.Rejected) { "Rejected evidence cannot be overridden" }
            return PackageRiskApproval(identify(review))
        }
        private fun identify(review: PackageRiskReview): String {
            val bytes = ByteArrayOutputStream()
            DataOutputStream(bytes).use { output ->
                (listOf(review.packageSha256, review.ruleVersion, review.coverage, review.status.name) + review.findings.sorted()).forEach {
                    val value = it.toByteArray(Charsets.UTF_8); output.writeInt(value.size); output.write(value)
                }
            }
            return MessageDigest.getInstance("SHA-256").digest(bytes.toByteArray()).joinToString("") { "%02x".format(it) }
        }
    }
}
