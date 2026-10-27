package com.modi.connect.peers

import com.modi.connect.core.peers.IPeerTargetCommands
import com.modi.connect.core.plugins.*
import java.util.UUID

internal class PeerTargetCommandsView(private val directory: PeerDirectory, private val caller: PluginInstanceId,
    resources: IResourceScope) : IPeerTargetCommands {
    private val gate = Any()
    private val owned = mutableSetOf<UUID>()
    private var closed = false
    init { resources.defer { close() } }
    override fun confirmTarget(observationId: UUID): UUID = synchronized(gate) {
        check(!closed) { "Command lease released" }
        directory.confirmTarget(caller, observationId).also(owned::add)
    }
    override fun clearTarget(confirmationId: UUID) = synchronized(gate) {
        check(!closed) { "Command lease released" }
        if (confirmationId !in owned) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        directory.clearTarget(caller, confirmationId); owned.remove(confirmationId); Unit
    }
    private fun close() = synchronized(gate) {
        if (!closed) { closed = true; owned.forEach { directory.clearTarget(caller, it) }; owned.clear() }
    }
}
