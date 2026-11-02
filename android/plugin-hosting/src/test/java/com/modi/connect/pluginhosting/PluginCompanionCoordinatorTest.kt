package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*
import com.modi.connect.core.connectivity.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class PluginCompanionCoordinatorTest {
    private val capability = CapabilityId.parse("community.example")
    private val companion = PluginId.parse("community.companion")
    private val source = "https://github.com/community/plugin"
    private fun binding() = ProtocolSessionBinding(PeerId.parse("local"), PeerId.parse("peer"), SessionId.parse("session"),
        ConnectionId.new(), ExecutionGeneration.from(1))
    private inner class Harness {
        var authenticated = true; var downloads = 0; var installs = 0; var reviewedId = companion.value
        var entered: CompletableDeferred<Unit>? = null; var continueDownload: CompletableDeferred<Unit>? = null; var owner: Job? = null
        var ignoreCancellation = false
        fun create(now: () -> Long = System::nanoTime) = PluginCompanionCoordinator({ authenticated }, { origin, current, lifetime ->
            downloads++; owner = lifetime; entered?.complete(Unit)
            coroutineScope {
                val handle = if (ignoreCancellation) null else lifetime.invokeOnCompletion { cancel() }
                try { continueDownload?.await(); ensureActive(); check(current()) }
                finally { handle?.dispose() }
            }
            PluginImportReview(UUID.randomUUID(), reviewedId, "1.0.0", "test", origin, "a".repeat(64),
                PluginReviewDisposition.NoKnownRisk, "test-only", "test.1", emptyList(), emptyList(), false)
        }, { _, accepted -> if (accepted) installs++; PluginImportResult.success("test") }, now)
    }
    private suspend fun receive(c: PluginCompanionCoordinator, binding: ProtocolSessionBinding, id: UUID = UUID.randomUUID()) =
        c.receive(id, binding, companion, source, listOf(RemoteCapabilityRequirement(capability, "^1.0.0", companion)))
    @Test fun `snapshot follows late capability publication and withdrawal`() = runBlocking { withTimeout(5000) {
        val binding = binding(); var published = false
        val manager = PluginCompanionCoordinator({ true }, { origin, _, _ -> PluginImportReview(UUID.randomUUID(), companion.value, "1.0.0", "test", origin, "a".repeat(64),
            PluginReviewDisposition.NoKnownRisk, "fixture", "test.1", emptyList(), emptyList(), false) }, { _, _ -> PluginImportResult.success("test") },
            getLocalCapabilities = { if (published) listOf(ProvidedService(capability, "1.0.0")) else emptyList() })
        val request = receive(manager, binding); manager.respond(request.requestId, true); manager.confirmInstall(request.requestId, true)
        assertEquals(PluginCompanionPhase.AwaitingCapability, manager.getSnapshots().single().phase)
        published = true; assertEquals(PluginCompanionPhase.Ready, manager.getSnapshots().single().phase)
        published = false; assertEquals(PluginCompanionPhase.AwaitingCapability, manager.getSnapshots().single().phase); manager.shutdown()
    } }
    @Test fun `request needs two local decisions and actual capability not install success`() = runBlocking { withTimeout(5000) {
        val h = Harness(); val c = h.create(); val binding = binding(); val request = receive(c, binding)
        assertEquals(PluginCompanionPhase.AwaitingConsent, request.phase); assertEquals(0, h.downloads)
        assertEquals(PluginCompanionPhase.AwaitingConsent, c.confirmInstall(request.requestId, true).phase); assertEquals(0, h.installs)
        assertEquals(PluginCompanionPhase.AwaitingConfirmation, c.respond(request.requestId, true).phase); assertEquals(1, h.downloads)
        assertEquals(0, h.installs); assertEquals(PluginCompanionPhase.AwaitingCapability, c.confirmInstall(request.requestId, true).phase)
        c.refreshLocalCapabilities(binding, listOf(ProvidedService(capability, "2.0.0")))
        assertEquals(PluginCompanionPhase.AwaitingCapability, c.getSnapshots().single().phase)
        c.refreshLocalCapabilities(binding, listOf(ProvidedService(capability, "1.5.0")))
        assertEquals(PluginCompanionPhase.Ready, c.getSnapshots().single().phase)
        c.confirmInstall(request.requestId, true); assertEquals(1, h.installs)
        h.authenticated = false; assertEquals(PluginCompanionPhase.Revoked, c.getSnapshots().single().phase); c.shutdown()
    } }
    @Test fun `unauthenticated revoked or rebound context cannot install`() = runBlocking { withTimeout(5000) {
        val h = Harness(); val c = h.create(); val binding = binding(); h.authenticated = false
        assertTrue(runCatching { receive(c, binding) }.isFailure); assertEquals(0, h.downloads)
        h.authenticated = true; val request = receive(c, binding)
        assertEquals(request.requestId, receive(c, binding, request.requestId).requestId)
        assertTrue(runCatching { receive(c, binding.copy(connectionGeneration = ExecutionGeneration.from(2)), request.requestId) }.isFailure)
        c.respond(request.requestId, true); h.authenticated = false
        assertEquals(PluginCompanionPhase.Revoked, c.confirmInstall(request.requestId, true).phase)
        assertFalse(h.owner!!.isActive); assertEquals(0, h.installs); c.shutdown()
    } }
    @Test fun `cancel and shutdown wait for owned download completion`() = runBlocking { withTimeout(5000) {
        val h = Harness().apply { entered = CompletableDeferred(); continueDownload = CompletableDeferred() }; val c = h.create()
        val request = receive(c, binding()); val pending = async { c.respond(request.requestId, true) }; h.entered!!.await()
        assertEquals(PluginCompanionPhase.Cancelled, c.cancel(request.requestId).phase); pending.await()
        assertEquals(0, h.installs); c.shutdown(); assertFalse(h.owner!!.isActive)
        assertTrue(runCatching { receive(c, binding()) }.isFailure)
    } }
    @Test fun `wrong package fails and decline does not download`() = runBlocking { withTimeout(5000) {
        val h = Harness().apply { reviewedId = "community.wrong" }; val c = h.create(); val request = receive(c, binding())
        assertEquals(PluginCompanionPhase.Failed, c.respond(request.requestId, true).phase); assertEquals(0, h.installs)
        val other = receive(c, binding()); assertEquals(PluginCompanionPhase.Declined, c.respond(other.requestId, false).phase)
        assertEquals(1, h.downloads); c.shutdown()
    } }
    @Test fun `expired review revokes owner and forbids late confirmation`() = runBlocking { withTimeout(5000) {
        var now = 0L; val h = Harness(); val c = h.create { now }; val request = receive(c, binding())
        c.respond(request.requestId, true); now = 660_000_000_000L
        assertEquals(PluginCompanionPhase.Expired, c.confirmInstall(request.requestId, true).phase)
        assertFalse(h.owner!!.isActive); assertEquals(0, h.installs); c.shutdown()
    } }
    @Test fun `shutdown waits for noncooperative owned work and cancellation is request scoped`() = runBlocking { withTimeout(5000) {
        val h = Harness().apply { entered = CompletableDeferred(); continueDownload = CompletableDeferred(); ignoreCancellation = true }; val c = h.create()
        val request = receive(c, binding()); val operation = async { c.respond(request.requestId, true) }; h.entered!!.await()
        val stopping = async { c.shutdown() }; yield(); assertFalse(stopping.isCompleted)
        h.continueDownload!!.complete(Unit); stopping.await(); operation.await(); assertEquals(0, h.installs)
        val other = Harness(); val live = other.create(); val a = receive(live, binding()); val b = receive(live, binding())
        live.cancel(a.requestId); live.respond(b.requestId, true)
        assertEquals(PluginCompanionPhase.AwaitingCapability, live.confirmInstall(b.requestId, true).phase)
        assertEquals(1, other.installs); live.shutdown()
    } }
    @Test fun `local paths and excess requests never download`() = runBlocking { withTimeout(5000) {
        val h = Harness(); val c = h.create()
        assertTrue(runCatching { c.receive(UUID.randomUUID(), binding(), companion, "local:import",
            listOf(RemoteCapabilityRequirement(capability, "^1.0.0", companion))) }.isFailure)
        repeat(32) { receive(c, binding()) }
        assertTrue(runCatching { receive(c, binding()) }.isFailure); assertEquals(0, h.downloads); c.shutdown()
    } }
    @Test fun `native revocation drains only exact binding and revokes issued nonce owner`() = runBlocking { withTimeout(5000) {
        val h = Harness(); val c = h.create(); val binding = binding(); val a = receive(c, binding); val b = receive(c, binding())
        c.respond(a.requestId, true); val owner = h.owner!!; c.revokeBinding(binding); assertFalse(owner.isActive)
        assertEquals(PluginCompanionPhase.Revoked, c.confirmInstall(a.requestId, true).phase)
        assertEquals(PluginCompanionPhase.AwaitingConfirmation, c.respond(b.requestId, true).phase); c.shutdown()
    } }
    @Test fun `already published local capability does not reinstall`() = runBlocking { withTimeout(5000) {
        val c = PluginCompanionCoordinator({ true }, { _, _, _ -> error("Must not download") }, { _, _ -> error("Must not install") },
            getLocalCapabilities = { listOf(ProvidedService(capability, "1.2.0")) })
        assertEquals(PluginCompanionPhase.Ready, receive(c, binding()).phase); c.shutdown()
    } }
    @Test fun `late session cleanup is idempotent after manager shutdown but cannot reopen requests`() = runBlocking { withTimeout(5000) {
        val h = Harness(); val c = h.create(); val binding = binding(); receive(c, binding)
        c.shutdown(); c.revokeBinding(binding); c.revokeBinding(binding)
        assertTrue(runCatching { receive(c, binding) }.isFailure); assertEquals(0, h.downloads)
    } }
}
