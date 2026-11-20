package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import com.modi.connect.platform.storage.AndroidIdentityProtection
import java.security.GeneralSecurityException
import java.security.KeyStore
import java.security.SecureRandom
import java.util.UUID
import org.junit.Assert.assertArrayEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class IdentityProtectionRuntimeTest {
    @Test fun protectedIdentityReopensAndRejectsTamperingAndMissingPlatformKey() {
        val alias = "modi.identity-test.${UUID.randomUUID()}"
        val keyStore = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        val protection = AndroidIdentityProtection(alias)
        val seed = ByteArray(32).also(SecureRandom()::nextBytes)
        assertFalse(keyStore.containsAlias(alias))
        val wrapped = try {
            val blob = protection.protect(seed)
            val another = protection.protect(seed)
            assertFalse(blob.copyOfRange(1, 13).contentEquals(another.copyOfRange(1, 13)))
            val reopened = AndroidIdentityProtection(alias)
            val decrypted = reopened.unprotect(blob)
            try { assertArrayEquals(seed, decrypted) }
            finally { decrypted.fill(0) }
            val modified = blob.copyOf()
            modified[modified.lastIndex] = (modified.last().toInt() xor 1).toByte()
            assertThrows(GeneralSecurityException::class.java) { reopened.unprotect(modified) }
            blob
        } finally {
            seed.fill(0)
            keyStore.deleteEntry(alias)
        }
        assertThrows(GeneralSecurityException::class.java) { protection.unprotect(wrapped) }
        assertFalse(keyStore.containsAlias(alias))
    }
}
