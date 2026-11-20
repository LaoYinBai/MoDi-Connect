package com.modi.connect.platform.storage

import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import java.security.GeneralSecurityException
import java.security.KeyStore
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Wraps a host-owned Ed25519 seed on devices without an admitted hardware signer. */
internal class AndroidIdentityProtection(private val alias: String = "modi.nextcore2.identity.v1") {
    fun protect(seed: ByteArray): ByteArray {
        require(seed.size == seedBytes)
        val store = openKeyStore()
        val key = if (store.containsAlias(alias)) readKey(store) else createKey()
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key)
        val iv = cipher.iv
        check(iv.size == ivBytes) { "Unsupported identity wrapping IV length" }
        cipher.updateAAD(purpose)
        return byteArrayOf(version) + iv + cipher.doFinal(seed)
    }

    fun unprotect(blob: ByteArray): ByteArray {
        if (blob.size != 1 + ivBytes + seedBytes + tagBits / 8 || blob[0] != version)
            throw GeneralSecurityException("Invalid wrapped identity format")
        val key = readKey(openKeyStore())
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.DECRYPT_MODE, key, GCMParameterSpec(tagBits, blob, 1, ivBytes))
        cipher.updateAAD(purpose)
        return cipher.doFinal(blob, 1 + ivBytes, blob.size - 1 - ivBytes)
    }

    private fun openKeyStore(): KeyStore = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }

    private fun readKey(store: KeyStore): SecretKey = store.getKey(alias, null) as? SecretKey
        ?: throw GeneralSecurityException("Identity wrapping key is unavailable")

    private fun createKey(): SecretKey = KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").run {
        init(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
            .setKeySize(256)
            .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
            .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
            .setRandomizedEncryptionRequired(true)
            .build())
        generateKey()
    }

    private companion object {
        val purpose = "MoDi.NextCore2.Identity.1".encodeToByteArray()
        const val seedBytes = 32
        const val ivBytes = 12
        const val tagBits = 128
        const val version: Byte = 1
    }
}
