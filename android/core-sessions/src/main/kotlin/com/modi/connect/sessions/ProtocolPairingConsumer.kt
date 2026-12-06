package com.modi.connect.sessions

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*
import java.nio.charset.CharacterCodingException
import java.time.Instant

private const val MAX_INVITATION_BYTES = 65_536

internal fun <T> useInvitationBytes(presentation: String, use: (ByteArray) -> T): T {
    require(presentation.length <= MAX_INVITATION_BYTES && presentation.isNotBlank() && '\u0000' !in presentation) {
        "Invalid invitation presentation"
    }
    val bytes = try { presentation.encodeToByteArray(throwOnInvalidSequence = true) }
    catch (error: CharacterCodingException) { throw IllegalArgumentException("Invalid invitation presentation", error) }
    try {
        require(bytes.size <= MAX_INVITATION_BYTES) { "Invalid invitation presentation" }
        return use(bytes)
    } finally { bytes.fill(0) }
}

/** Native consumer only. It never serializes a wire/QR format or authenticates a peer. */
internal class ProtocolPairingConsumer(private val protocol: IProtocolControl, private val transports: TransportRuntime,
    private val resources: IResourceScope, private val currentCaller: (PluginInstanceId) -> Boolean) {
    private fun require(caller: PluginInstanceId, preview: Boolean = false): IProtocolPairingControl {
        if (!currentCaller(caller)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        val status = protocol.getSnapshot()
        fun supports(capability: String) = status.supportedFeatures.any {
            it.capabilityId.value == capability && it.contractVersion == "0.1.0"
        }
        val available = (status.failure == null && supports("protocol.invitations")) ||
            (preview && supports("protocol.invitation-preview"))
        if (!available || protocol !is IProtocolPairingControl)
            throw ProtocolCapabilityUnavailableException(status.failure?.diagnostic ?: "APPROVED_PROTOCOL_MISSING_INVITATIONS")
        return protocol
    }
    fun checkAvailable(caller: PluginInstanceId) { require(caller) }
    private fun validateExpiry(expires: Instant) { val now = Instant.now(); require(expires.isAfter(now) && !expires.isAfter(now.plusSeconds(600))) { "Invalid invitation expiry" } }
    private fun validateEndpoints(endpoints: List<ProtocolInvitationEndpoint>) {
        val providers = transports.getProviders().map { it.id }.toSet()
        require(endpoints.size in 1..8 && endpoints.distinct().size == endpoints.size && endpoints.all { it.provider in providers && it.endpoint.value.isNotBlank() }) { "Unsupported invitation endpoints" }
    }
    suspend fun read(caller: PluginInstanceId, presentation: String): ProtocolInvitationTarget {
        val pairing = require(caller, preview = true); useInvitationBytes(presentation) {}; val call = resources.createChild()
        var result: ProtocolInvitationTarget? = null; var failure: Throwable? = null
        try {
            val work = call.resources.launch { try { result = pairing.readInvitation(presentation) } catch (error: Throwable) { failure = error } }
            work.awaitCompletion(); currentCoroutineContext().ensureActive(); require(caller, preview = true); failure?.let { throw it }
            val target = checkNotNull(result); validateExpiry(target.expiresAt); validateEndpoints(target.endpoints)
            require(PeerId.tryParse(target.expectedPeer.value) != null)
            return ProtocolInvitationTarget(target.expectedPeer, target.endpoints, target.expiresAt, target.authorizationMode)
        } finally { withContext(NonCancellable) { call.release() } }
    }
    suspend fun create(caller: PluginInstanceId, localPeer: PeerId, endpoints: List<ProtocolInvitationEndpoint>,
        mode: ProtocolAuthorizationMode = ProtocolAuthorizationMode.LongTerm): OwnedInvitation {
        val pairing = require(caller); validateEndpoints(endpoints); require(PeerId.tryParse(localPeer.value) != null)
        val call = resources.createChild(); var result: ProtocolInvitationDocument? = null; var failure: Throwable? = null
        try {
            val work = call.resources.launch {
                try { result = pairing.createInvitation(localPeer, endpoints.toList(), Instant.now().plusSeconds(120), mode, call.resources) }
                catch (error: Throwable) { failure = error }
            }
            work.awaitCompletion(); currentCoroutineContext().ensureActive(); require(caller); failure?.let { throw it }
            val document = checkNotNull(result); validateExpiry(document.expiresAt); useInvitationBytes(document.presentation) {}
            return OwnedInvitation(document, call)
        } catch (error: Throwable) { withContext(NonCancellable) { call.release() }; throw error }
    }
}
/** Issuer-only lifetime; release never closes a Session or a different invitation. */
class OwnedInvitation internal constructor(val document: ProtocolInvitationDocument, private val resources: IChildResourceScope) {
    suspend fun release() = resources.release()
}
