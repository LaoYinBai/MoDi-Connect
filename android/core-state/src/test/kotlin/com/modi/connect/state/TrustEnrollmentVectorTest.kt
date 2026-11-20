package com.modi.connect.state

import com.google.gson.JsonParser
import java.security.MessageDigest
import java.util.HexFormat
import java.util.UUID
import org.junit.Assert.assertEquals
import org.junit.Test

class TrustEnrollmentVectorTest {
    @Test fun domainAndDelegatedEnrollmentMatchSharedTranscripts() {
        val vector = checkNotNull(javaClass.getResourceAsStream("/nextcore2-trust-enrollment-vector.json"))
            .bufferedReader().use { JsonParser.parseReader(it).asJsonObject }
        fun field(name: String) = vector.get(name).asString
        fun pattern(name: String, count: Int) = field(name).repeat(count)
        val domain = StoredTrustDomain(UUID.fromString(field("domainId")), pattern("authorityPeerByte", 32),
            pattern("authorityPublicKeyByte", 32), vector.get("rootRevision").asLong)
        val admission = StoredAdmission(pattern("instanceByte", 16), pattern("logicalSessionByte", 16),
            pattern("localPeerByte", 32), pattern("remotePeerByte", 32), vector.get("identityAlgorithm").asInt,
            pattern("publicKeyByte", 32), pattern("bindingDigestByte", 32), pattern("mechanismDigestByte", 32),
            pattern("authorizationByte", 16), field("grantRevisionHex").toLong(16), field("grantDeadlineHex"),
            pattern("permissionDigestByte", 32), false)

        val hex = HexFormat.of()
        val digest = MessageDigest.getInstance("SHA-256")
        assertEquals(field("enrollmentSha256"), hex.formatHex(digest.digest(domain.enrollmentMessage(admission))))
        val issuer = hex.parseHex(pattern("issuerKeyByte", 32))
        assertEquals(field("delegationSha256"), hex.formatHex(digest.digest(domain.delegationMessage(admission, issuer))))
    }
}
