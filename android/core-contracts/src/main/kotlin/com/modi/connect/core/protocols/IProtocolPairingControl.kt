package com.modi.connect.core.protocols

import com.modi.connect.core.connectivity.*
import com.modi.connect.core.plugins.*
import java.time.Instant
import java.util.Collections

data class ProtocolInvitationEndpoint(val provider: TransportProviderId, val endpoint: TransportEndpoint)
/** Presentation is not authentication; only the approved protocol serializes it. */
data class ProtocolInvitationDocument(val presentation: String, val expiresAt: Instant)
/** A parsed invitation only locks a target; Session admission must authenticate that exact Peer. */
class ProtocolInvitationTarget @JvmOverloads constructor(
    val expectedPeer: PeerId,
    endpoints: List<ProtocolInvitationEndpoint>,
    val expiresAt: Instant,
    val authorizationMode: ProtocolAuthorizationMode = ProtocolAuthorizationMode.LongTerm,
) {
    val endpoints: List<ProtocolInvitationEndpoint> = Collections.unmodifiableList(ArrayList(endpoints))
}
interface IProtocolPairingControl : IHostControl {
    /** Issuer state/tasks/keys belong to resources and expire/revoke with it. Does not open a transport. */
    suspend fun createInvitation(localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>, expiresAt: Instant,
        resources: IResourceScope): ProtocolInvitationDocument
    suspend fun createInvitation(localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>, expiresAt: Instant,
        mode: ProtocolAuthorizationMode, resources: IResourceScope): ProtocolInvitationDocument =
        if (mode == ProtocolAuthorizationMode.LongTerm) createInvitation(localPeer, endpoints, expiresAt, resources)
        else throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_TEMPORARY_INVITATION")
    /** Bounded local parse only; never connects, installs or authenticates. */
    suspend fun readInvitation(presentation: String): ProtocolInvitationTarget
}
