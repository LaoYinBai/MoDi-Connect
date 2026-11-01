package com.modi.connect.pluginhosting

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import kotlinx.coroutines.withTimeout
import okhttp3.*
import okhttp3.HttpUrl.Companion.toHttpUrl
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.URI
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** Bounded data download, not package execution or publisher authentication. No updater/PAT/cookie use. */
internal class PluginArtifactDownload(client: OkHttpClient) {
    // Shares only this source client's owned pool/dispatcher, never the application's updater client.
    private val client = client.newBuilder().callTimeout(120, TimeUnit.SECONDS)
        .followRedirects(false).followSslRedirects(false).build()
    suspend fun download(artifact: ResolvedPluginArtifact, remainingBudget: Int): VerifiedPluginPackage = withContext(Dispatchers.IO) {
        withTimeout(120_000L) {
            require(artifact.platform == "android-dex" && artifact.source.kind != PluginSourceKind.LocalFile && remainingBudget > 0)
            val maximum = minOf(67108864, remainingBudget)
            var address = artifact.downloadUri
            var redirects = 0
            while (true) {
                validateAddress(address)
                val hop = read(address, maximum)
                val next = hop.redirect
                if (next != null) { require(redirects++ < 5) { "Redirect budget exceeded" }; address = next; continue }
                return@withTimeout artifact.verifyDownloadedBytes(requireNotNull(hop.bytes))
            }
            @Suppress("UNREACHABLE_CODE") error("No artifact")
        }
    }
    private suspend fun read(address: URI, maximum: Int): Hop = suspendCancellableCoroutine { continuation ->
        val request = Request.Builder().url(address.toASCIIString()).header("Accept", "application/octet-stream")
            .header("User-Agent", "MoDi.PluginMetadata").build()
        val call = client.newCall(request); continuation.invokeOnCancellation { call.cancel() }
        call.enqueue(object : Callback {
            override fun onFailure(call: Call, error: IOException) { if (continuation.isActive) continuation.resumeWithException(error) }
            override fun onResponse(call: Call, response: Response) {
                try {
                    val result = response.use {
                        if (it.code in listOf(301, 302, 303, 307, 308)) {
                            val location = requireNotNull(it.header("Location")) { "Missing redirect address" }
                            Hop(null, URI(requireNotNull(it.request.url.resolve(location)).toString()))
                        } else {
                            require(it.isSuccessful) { "Artifact HTTP ${it.code}" }
                            val body = requireNotNull(it.body); require(body.contentLength() <= maximum)
                            val output = ByteArrayOutputStream()
                            body.byteStream().use { input ->
                                val buffer = ByteArray(81920)
                                while (true) {
                                    val count = input.read(buffer); if (count < 0) break
                                    require(output.size().toLong() + count <= maximum) { "Archive budget exceeded" }
                                    output.write(buffer, 0, count)
                                }
                            }
                            Hop(output.toByteArray(), null)
                        }
                    }
                    if (continuation.isActive) continuation.resume(result)
                } catch (error: Exception) { if (continuation.isActive) continuation.resumeWithException(error) }
            }
        })
    }
    private fun validateAddress(address: URI) {
        require(address.isAbsolute && address.scheme == "https" && address.userInfo == null && address.fragment == null && address.toString().length <= 4096)
        val host = address.toASCIIString().toHttpUrl().host
        require(host.trimEnd('.') != "localhost")
        // Numeric literals only: do not perform an extra DNS resolution as an authorization check.
        if (host.contains(':') || Regex("[0-9.]+").matches(host))
            require(!java.net.InetAddress.getByName(host).isLoopbackAddress) { "Loopback artifact address" }
    }
    private data class Hop(val bytes: ByteArray?, val redirect: URI?)
}
