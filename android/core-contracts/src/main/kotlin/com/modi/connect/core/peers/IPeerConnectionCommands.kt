package com.modi.connect.core.peers

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.TransportProviderDescriptor

/** Explicit selected-UI commands, never discovery authorization or an ordinary plugin service. */
interface IPeerConnectionCommands : IHostControl {
    fun getPeers(): PeerDirectorySnapshot
    fun getProviders(): List<TransportProviderDescriptor>
    fun getSessions(): List<ProtocolSessionSnapshot>
    suspend fun readInvitation(presentation: String): ProtocolInvitationTarget
    suspend fun connectObservation(observation: java.util.UUID): ProtocolSessionSnapshot
    suspend fun connectInvitation(presentation: String, selected: ProtocolInvitationEndpoint): ProtocolSessionSnapshot
    suspend fun createInvitation(providers: List<TransportProviderId>): IPeerInvitationLease
    suspend fun listen(provider: TransportProviderId)
    suspend fun forgetPeer(peer: PeerId)
}
/** Closes only this invitation; Sessions and independently owned listeners survive. */
interface IPeerInvitationLease : IHostControl {
    val document: ProtocolInvitationDocument
    suspend fun close()
}
