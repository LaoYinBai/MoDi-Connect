package com.modi.connect.pluginhosting

import kotlinx.coroutines.runBlocking
import okhttp3.*
import okhttp3.ResponseBody.Companion.toResponseBody
import okio.Buffer
import org.junit.Assert.*
import org.junit.Test
import java.net.URI
import java.util.concurrent.atomic.AtomicInteger
import java.util.concurrent.atomic.AtomicBoolean

class PluginArtifactDownloadTest {
    private val hadCredentials = AtomicBoolean()
    private fun artifact() = ResolvedPluginArtifact(PluginSource.parse("npm:example-plugin"), "0.2.0", "android-dex",
        URI("https://example.org/package.zip"), "0".repeat(64))
    private fun client(reply: (Request) -> Response) = PluginSourceMetadataClient(OkHttpClient.Builder().addInterceptor { chain ->
        if (chain.request().header("Authorization") != null || chain.request().header("Cookie") != null) hadCredentials.set(true)
        reply(chain.request())
    }.build())
    private fun response(request: Request, code: Int = 200, location: String? = null, body: ResponseBody = "not-a-package".toResponseBody()): Response =
        Response.Builder().request(request).protocol(Protocol.HTTP_1_1).code(code).message("test").body(body)
            .apply { if (location != null) header("Location", location) }.build()

    @Test fun `redirects cannot downgrade include credentials or reach literal loopback`() = runBlocking {
        for (location in listOf("http://cdn.example.org/p.zip", "https://user:secret@example.org/p.zip", "https://127.0.0.1/p.zip", "https://[::1]/p.zip")) {
            val calls = AtomicInteger()
            client { request -> calls.incrementAndGet(); response(request, 302, location) }.use { source ->
                assertTrue(runCatching { source.download(artifact()) }.isFailure)
                assertEquals(1, calls.get())
                assertFalse(hadCredentials.get())
            }
        }
    }
    @Test fun `redirect loops and archive budgets are bounded without huge allocations`() = runBlocking {
        val calls = AtomicInteger()
        client { request -> calls.incrementAndGet(); response(request, 302, "https://example.org/loop") }.use { source ->
            assertTrue(runCatching { source.download(artifact()) }.isFailure); assertTrue(calls.get() in 1..6)
            assertFalse(hadCredentials.get())
        }
        client { request -> response(request, body = object : ResponseBody() {
            override fun contentType(): MediaType? = null
            override fun contentLength(): Long = 67108865
            override fun source() = Buffer()
        }) }.use { source -> assertTrue(runCatching { source.download(artifact()) }.isFailure) }
    }
    @Test fun `hash mismatch never reaches package parsing or execution`() = runBlocking {
        client { request -> response(request) }.use { source ->
            val failure = runCatching { source.download(artifact()) }.exceptionOrNull()
            assertTrue("$failure", failure is IllegalArgumentException)
            assertTrue(failure?.message.orEmpty().contains("hash", true))
        }
    }
}
