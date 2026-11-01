package com.modi.connect.pluginhosting

import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import okhttp3.*
import java.io.ByteArrayOutputStream
import java.io.Closeable
import java.io.IOException
import java.net.URI
import java.net.URLEncoder
import java.util.concurrent.TimeUnit
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** Untrusted resolved data only; parsing is never permission to download/execute a payload. */
data class ResolvedPluginArtifact(val source: PluginSource, val version: String, val platform: String, val downloadUri: URI, val sha256: String) {
    fun verifyDownloadedBytes(bytes: ByteArray): VerifiedPluginPackage = VerifiedPluginPackage.read(bytes, sha256, platform).also {
        require(it.declaration.manifest.version == version) { "Downloaded artifact differs from metadata version" }
    }
}

/** Dedicated public metadata client. No updater credentials/cookies, redirects, package managers or installation scripts. */
class PluginSourceMetadataClient internal constructor(private val client: OkHttpClient) : Closeable {
    constructor() : this(OkHttpClient.Builder().callTimeout(20, TimeUnit.SECONDS).connectTimeout(10, TimeUnit.SECONDS)
        .readTimeout(10, TimeUnit.SECONDS).followRedirects(false).followSslRedirects(false)
        .authenticator(Authenticator.NONE).proxyAuthenticator(Authenticator.NONE).cookieJar(CookieJar.NO_COOKIES).build())
    private val downloads = PluginArtifactDownload(client)
    suspend fun download(artifact: ResolvedPluginArtifact, remainingBudget: Int = 67108864): VerifiedPluginPackage =
        downloads.download(artifact, remainingBudget)
    suspend fun resolve(source: PluginSource, platform: String): ResolvedPluginArtifact = withContext(Dispatchers.IO) {
        require(source.kind != PluginSourceKind.LocalFile) { "Local import has no remote metadata endpoint" }
        require(platform in listOf("windows-managed", "android-dex"))
        val endpoint = if (source.kind == PluginSourceKind.GitHubRepository)
            "https://api.github.com/repos/${URI(source.identity).path.trim('/')}/releases/latest"
        else "https://registry.npmjs.org/${URLEncoder.encode(source.identity.removePrefix("npm:"), "UTF-8")}/latest"
        val request = Request.Builder().url(endpoint).header("Accept", "application/json")
            .header("User-Agent", "MoDi.PluginMetadata").header("Cache-Control", "no-cache").build()
        val bytes = suspendCancellableCoroutine<ByteArray> { continuation ->
            val call = client.newCall(request)
            continuation.invokeOnCancellation { call.cancel() }
            call.enqueue(object : Callback {
                override fun onFailure(call: Call, error: IOException) { if (continuation.isActive) continuation.resumeWithException(error) }
                override fun onResponse(call: Call, response: Response) {
                    try {
                        val result = response.use {
                            require(it.isSuccessful) { "Metadata HTTP ${it.code}" }
                            val body = requireNotNull(it.body); require(body.contentLength() <= 1048576)
                            val output = ByteArrayOutputStream()
                            body.byteStream().use { input ->
                                val buffer = ByteArray(8192)
                                while (true) {
                                    val count = input.read(buffer); if (count < 0) break
                                    require(output.size() + count <= 1048576) { "Metadata budget exceeded" }; output.write(buffer, 0, count)
                                }
                            }
                            output.toByteArray()
                        }
                        if (continuation.isActive) continuation.resume(result)
                    } catch (error: Exception) { if (continuation.isActive) continuation.resumeWithException(error) }
                }
            })
        }
        parse(source, platform, bytes)
    }
    override fun close() {
        client.dispatcher.cancelAll(); client.connectionPool.evictAll()
        val executor = client.dispatcher.executorService; executor.shutdown()
        try { check(executor.awaitTermination(5, TimeUnit.SECONDS)) { "Public source callbacks did not finish cleanup" } }
        catch (error: InterruptedException) { Thread.currentThread().interrupt(); throw IOException("Source cleanup interrupted", error) }
    }

    companion object {
        fun parse(source: PluginSource, platform: String, bytes: ByteArray): ResolvedPluginArtifact {
            require(source.kind != PluginSourceKind.LocalFile) { "Local import is not remote provenance" }
            try {
                require(platform in listOf("windows-managed", "android-dex"))
                val root = PluginPackageDeclaration.parseStrictObject(bytes, 1048576)
                val version: String; val url: String; val hash: String
                if (source.kind == PluginSourceKind.GitHubRepository) {
                    require(root["draft"] == false) { "Missing draft status or unpublished release" }
                    version = root["tag_name"].text().removePrefix("v")
                    val assets = root["assets"] as? List<*> ?: error("Missing assets")
                    require(assets.size <= 128) { "Asset budget exceeded" }
                    val candidates = assets.map { it.obj() }.filter { it["name"] == "modi-plugin-$platform.zip" }
                    require(candidates.size == 1) { "Missing/ambiguous native plugin artifact" }
                    url = candidates.single()["browser_download_url"].text()
                    val digest = candidates.single()["digest"].text(); require(digest.startsWith("sha256:")); hash = digest.removePrefix("sha256:")
                } else {
                    require(root["name"] == source.identity.removePrefix("npm:")) { "Registry identity mismatch" }
                    version = root["version"].text()
                    val artifact = root["modiPlugin"].obj()["artifacts"].obj()[platform].obj()
                    url = artifact["url"].text(); hash = artifact["sha256"].text()
                    // scripts/dist.tarball are ignored. No npm command or script runner exists here.
                }
                require(version.length in 1..128 && PluginPackageDeclaration.canonicalVersion(version) && Regex("[a-fA-F0-9]{64}").matches(hash) && url.length in 1..4096)
                val uri = URI(url)
                require(uri.scheme == "https" && uri.host != null && uri.userInfo == null && uri.fragment == null &&
                    uri.host.lowercase() !in listOf("localhost", "127.0.0.1", "[::1]")) { "Invalid artifact address" }
                return ResolvedPluginArtifact(source, version, platform, uri, hash.lowercase())
            } catch (error: Exception) { throw IllegalArgumentException("Invalid plugin source metadata", error) }
        }
        @Suppress("UNCHECKED_CAST") private fun Any?.obj() = this as? Map<String, Any?> ?: throw IllegalArgumentException("Expected metadata object")
        private fun Any?.text() = this as? String ?: throw IllegalArgumentException("Expected metadata text")
    }
}
