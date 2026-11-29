package net.bentley734.iplex

import android.content.Context
import android.security.keystore.KeyGenParameterSpec
import android.security.keystore.KeyProperties
import android.util.Base64
import java.io.IOException
import java.security.KeyStore
import java.util.UUID
import javax.crypto.Cipher
import javax.crypto.KeyGenerator
import javax.crypto.SecretKey
import javax.crypto.spec.GCMParameterSpec

/** Only encrypted account credentials are persisted; the key never leaves AndroidKeyStore. */
internal class CredentialStore(context: Context) {
    private val preferences = context.applicationContext.getSharedPreferences("plex-credentials", Context.MODE_PRIVATE)
    private val alias = "net.bentley734.iplex.plex-account"

    val clientIdentifier: String
        get() = synchronized(this) {
            preferences.getString("client", null)?.takeIf { runCatching { UUID.fromString(it) }.isSuccess }
                ?: UUID.randomUUID().toString().also { preferences.edit().putString("client", it).commit() }
        }

    @Synchronized
    fun accountToken(): String? {
        val encoded = preferences.getString("account", null) ?: return null
        return try {
            val parts = encoded.split(':')
            require(parts.size == 2)
            val iv = Base64.decode(parts[0], Base64.NO_WRAP)
            val ciphertext = Base64.decode(parts[1], Base64.NO_WRAP)
            require(iv.size == 12 && ciphertext.size in 17..8192)
            val cipher = Cipher.getInstance("AES/GCM/NoPadding")
            cipher.init(Cipher.DECRYPT_MODE, key(), GCMParameterSpec(128, iv))
            cipher.updateAAD(alias.toByteArray(Charsets.UTF_8))
            String(cipher.doFinal(ciphertext), Charsets.UTF_8)
        } catch (_: Exception) {
            // Restored preferences cannot be decrypted without their original device key.
            preferences.edit().remove("account").commit()
            null
        }
    }

    @Synchronized
    fun saveAccountToken(token: String) {
        val cipher = Cipher.getInstance("AES/GCM/NoPadding")
        cipher.init(Cipher.ENCRYPT_MODE, key())
        cipher.updateAAD(alias.toByteArray(Charsets.UTF_8))
        val ciphertext = cipher.doFinal(token.toByteArray(Charsets.UTF_8))
        val value = Base64.encodeToString(cipher.iv, Base64.NO_WRAP) + ":" +
            Base64.encodeToString(ciphertext, Base64.NO_WRAP)
        if (!preferences.edit().putString("account", value).commit()) {
            throw IOException("The Plex sign-in could not be saved on this device.")
        }
    }

    @Synchronized
    fun clearAccountToken() { preferences.edit().remove("account").commit() }

    private fun key(): SecretKey {
        val store = KeyStore.getInstance("AndroidKeyStore").apply { load(null) }
        (store.getKey(alias, null) as? SecretKey)?.let { return it }
        return KeyGenerator.getInstance(KeyProperties.KEY_ALGORITHM_AES, "AndroidKeyStore").run {
            init(KeyGenParameterSpec.Builder(alias, KeyProperties.PURPOSE_ENCRYPT or KeyProperties.PURPOSE_DECRYPT)
                .setBlockModes(KeyProperties.BLOCK_MODE_GCM)
                .setEncryptionPaddings(KeyProperties.ENCRYPTION_PADDING_NONE)
                .setRandomizedEncryptionRequired(true)
                .build())
            generateKey()
        }
    }
}
