package com.modi.connect.state

import com.google.gson.JsonParser
import java.io.IOException
import java.security.MessageDigest
import java.util.HexFormat
import org.junit.Assert.assertEquals
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertThrows
import org.junit.Test

class TrustEnrollmentVectorTest {
    @Test fun trustBackupMatchesAnIndependentlySealedFileAndRejectsAnInvalidSignature() {
        val vector = checkNotNull(javaClass.getResourceAsStream("/nextcore2-trust-backup-vector.json"))
            .bufferedReader().use { JsonParser.parseReader(it).asJsonObject }
        val hex = HexFormat.of()
        fun field(name: String) = vector.get(name).asString
        fun bytes(name: String) = hex.parseHex(field(name))
        val root = StoredTrustDomain(field("domain"), field("authority"), field("publicKey"), 1)
        fun verify(key: ByteArray, message: ByteArray, signature: ByteArray): Boolean {
            assertArrayEquals(bytes("publicKey"), key)
            assertEquals(field("signatureMessageHash"), hex.formatHex(MessageDigest.getInstance("SHA-256").digest(message)))
            return signature.contentEquals(bytes("signature"))
        }

        val snapshot = TrustConfigurationBackup.open(bytes("valid"), bytes("key"), root, ::verify)
        assertEquals(4L, snapshot.sourceRevision)
        assertEquals("备份 ✓", snapshot.peers.single().alias)
        assertEquals(3L, snapshot.grants.single().revision)
        assertEquals("33".repeat(32), snapshot.revokedPeers.single())
        assertThrows(IOException::class.java) { TrustConfigurationBackup.open(bytes("invalidSignature"), bytes("key"), root, ::verify) }
        fun verifyRecovery(key: ByteArray, message: ByteArray, signature: ByteArray): Boolean {
            assertArrayEquals(bytes("publicKey"), key)
            assertEquals(field("recoveryRootMessageHash"), hex.formatHex(MessageDigest.getInstance("SHA-256").digest(message)))
            return signature.contentEquals(bytes("recoveryRootSignature"))
        }
        val recoveryHash = TrustBackupEnvelope.open(TrustBackupKind.Recovery, bytes("recoveryCapsule"), bytes("key"), root,
            ::verifyRecovery) { payload ->
            hex.formatHex(MessageDigest.getInstance("SHA-256").apply { update(payload) }.digest())
        }
        assertEquals(field("recoveryPayloadHash"), recoveryHash)
    }

    @Test fun domainAndDelegatedEnrollmentMatchSharedTranscripts() {
        val vector = checkNotNull(javaClass.getResourceAsStream("/nextcore2-trust-enrollment-vector.json"))
            .bufferedReader().use { JsonParser.parseReader(it).asJsonObject }
        fun field(name: String) = vector.get(name).asString
        fun pattern(name: String, count: Int) = field(name).repeat(count)
        val domain = StoredTrustDomain(field("domainId"), pattern("authorityPeerByte", 32),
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
        val recovery = pattern("recoveryKeyByte", 32)
        fun expect(name: String, message: ByteArray) = assertEquals(field(name), hex.formatHex(digest.digest(message)))
        expect("recoveryPossessionSha256", StoredRecoveryAuthority.message(domain, admission.localPeer, 1, recovery, 19))
        expect("recoveryRegistrationSha256", StoredRecoveryAuthority.message(domain, admission.localPeer, 1, recovery))
        expect("recoveryRevocationSha256", StoredRecoveryAuthority.message(domain, admission.localPeer, 2, null))
        expect("recoveryEnrollmentSha256", StoredRecoveryAuthority.enrollmentMessage(domain, admission, 3))
    }
}
