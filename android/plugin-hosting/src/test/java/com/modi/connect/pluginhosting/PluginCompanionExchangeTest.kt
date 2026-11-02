package com.modi.connect.pluginhosting

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.runtime.OwnedResourceScope
import kotlinx.coroutines.*
import kotlinx.coroutines.channels.Channel
import kotlinx.coroutines.flow.receiveAsFlow
import org.junit.Assert.*
import org.junit.Test
import java.util.UUID

class PluginCompanionExchangeTest {
    private fun binding() = ProtocolSessionBinding(PeerId.parse("local"), PeerId.parse("remote"), SessionId.parse("test"), ConnectionId.new(), ExecutionGeneration.from(1))
    @Test fun `authenticated proposal only asks consent and local refusal is relayed`() = runBlocking { withTimeout(5000) {
        val binding = binding(); var downloads = 0; val scope = OwnedResourceScope(); val wire = Wire(binding)
        val manager = PluginCompanionCoordinator({ it == binding }, { _, _, _ -> downloads++; error("No consent") }, { _, _ -> PluginImportResult.success("test") })
        val exchange = PluginCompanionExchange(manager, { it == binding }, 10); exchange.attach(binding, wire, scope)
        val id = UUID.randomUUID(); val plugin = PluginId.parse("community.companion")
        wire.events.send(ProtocolCompanionRequest(binding, id, plugin, "https://github.com/community/plugin", listOf(RemoteCapabilityRequirement(CapabilityId.parse("example.capability"), "^1.0.0", plugin))))
        assertEquals(PluginCompanionPhase.AwaitingConsent, wire.decisions.receive().phase); assertEquals(0, downloads)
        manager.respond(id, false); assertEquals(PluginCompanionPhase.Declined, wire.decisions.receive().phase); assertEquals(0, downloads)
        exchange.shutdown(); manager.shutdown(); scope.stop()
    } }
    @Test fun `outgoing decision is correlated and revoked binding cannot send`() = runBlocking { withTimeout(5000) {
        val binding = binding(); var authorized = true; val scope = OwnedResourceScope(); val wire = Wire(binding)
        val manager = PluginCompanionCoordinator({ authorized }, { _, _, _ -> error("No consent") }, { _, _ -> PluginImportResult.success("test") })
        val exchange = PluginCompanionExchange(manager, { authorized }, 10); exchange.attach(binding, wire, scope)
        val plugin = PluginId.parse("community.companion"); val request = ProtocolCompanionRequest(binding, UUID.randomUUID(), plugin, "https://github.com/community/plugin", listOf(RemoteCapabilityRequirement(CapabilityId.parse("example.capability"), "^1.0.0", plugin)))
        exchange.sendRequest(request); assertEquals(1, wire.requests)
        wire.events.send(ProtocolCompanionDecision(binding, request.requestId, PluginCompanionPhase.Ready))
        while (exchange.getRemoteDecisions(binding).isEmpty()) delay(1)
        assertEquals(PluginCompanionPhase.Ready, exchange.getRemoteDecisions(binding).single().phase)
        authorized = false; assertTrue(runCatching { exchange.sendRequest(request) }.isFailure); assertEquals(1, wire.requests)
        exchange.shutdown(); manager.shutdown(); scope.stop()
    } }
    @Test fun `foreign generation is quarantined without requesting consent`() = runBlocking { withTimeout(5000) {
        val binding = binding(); val scope = OwnedResourceScope(); val wire = Wire(binding)
        val manager = PluginCompanionCoordinator({ it == binding }, { _, _, _ -> error("No consent") }, { _, _ -> PluginImportResult.success("test") })
        val exchange = PluginCompanionExchange(manager, { it == binding }, 10); exchange.attach(binding, wire, scope)
        val plugin = PluginId.parse("community.companion")
        wire.events.send(ProtocolCompanionRequest(binding.copy(connectionGeneration = ExecutionGeneration.from(2)), UUID.randomUUID(), plugin, "https://github.com/community/plugin", listOf(RemoteCapabilityRequirement(CapabilityId.parse("example.capability"), "^1.0.0", plugin))))
        while (exchange.getFailure(binding) == null) delay(1)
        assertTrue(manager.getSnapshots().isEmpty()); assertTrue(wire.decisions.tryReceive().isFailure)
        exchange.shutdown(); manager.shutdown(); scope.stop()
    } }
    private class Wire(override val binding: ProtocolSessionBinding) : IProtocolCompanionSession {
        val events = Channel<ProtocolCompanionEvent>(Channel.UNLIMITED); val decisions = Channel<ProtocolCompanionDecision>(Channel.UNLIMITED); var requests = 0
        override fun receiveEvents() = events.receiveAsFlow()
        override suspend fun sendRequest(request: ProtocolCompanionRequest) { currentCoroutineContext().ensureActive(); requests++ }
        override suspend fun sendDecision(decision: ProtocolCompanionDecision) { decisions.send(decision) }
    }
}
