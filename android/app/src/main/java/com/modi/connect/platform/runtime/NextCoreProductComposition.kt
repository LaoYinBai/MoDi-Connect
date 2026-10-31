package com.modi.connect.platform.runtime

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.peers.*
import com.modi.connect.sessions.*
import com.modi.connect.state.*
import com.modi.connect.runtime.*
import kotlinx.coroutines.*
import java.io.File

/** Trusted native composition, outside the generic kernel. C01 owns real Peer/Session roots;
 * remaining plugins are assembled in subsequent takeover slices before production adoption.
 * open performs profile I/O; the native startup owner must call it off the UI dispatcher. */
internal class NextCoreProductComposition private constructor(val state: NextCoreStateStore) {
    val localPeer = PeerId.parse(state.getSnapshot().localPeer)
    val peers = PeerDirectory(StatePeerMemoryStore(state))
    val sessions = SessionRegistry(localPeer)
    val connections = ConnectionLeasePool(sessions)
    val host = PluginRuntimeHost(listOf(
        HostPluginDefinition(PeerDirectoryPlugin.declaration, { PeerDirectoryPlugin(peers) }),
        HostPluginDefinition(SessionDirectoryPlugin.declaration, { SessionDirectoryPlugin(sessions, connections) }),
    ))
    private val gate = Any()
    private var shutdown: Deferred<Unit>? = null
    suspend fun initialize() = host.initialize()
    suspend fun shutdown() {
        val task = synchronized(gate) {
            shutdown ?: run {
                val root = SupervisorJob()
                CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) {
                    try {
                        host.shutdown()
                        // Failed cleanup keeps the profile lock; uncertain resources must not get another owner.
                        state.close()
                    } finally { root.complete() }
                }.also { shutdown = it }
            }
        }
        task.start(); task.await()
    }
    companion object {
        fun open(ownedProfileRoot: File): NextCoreProductComposition {
            val state = NextCoreStateStore.open(ownedProfileRoot)
            return try { NextCoreProductComposition(state) } catch (error: Throwable) { state.close(); throw error }
        }
    }
}
