package com.modi.connect.sessions

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.peers.PakeSecretCode
import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import java.util.Arrays

internal fun requireAdmission(protocol: IProtocolControl?, qr: Boolean = false): IProtocolAdmissionControl {
    val status = protocol?.getSnapshot()
    fun supports(id: String) = status?.supportedFeatures?.any {
        it.capabilityId.value == id && it.contractVersion == "0.1.0"
    } == true
    val available = qr && supports("protocol.qr-admission") ||
        supports("protocol.admission") && supports("protocol.sessions")
    if (protocol !is IProtocolAdmissionControl || status?.failure != null || !available)
        throw ProtocolCapabilityUnavailableException(status?.failure?.diagnostic ?: "APPROVED_PROTOCOL_MISSING_IDENTITY_ADMISSION")
    return protocol
}

/** Owns wire on entry; no topology before verified identity. Drain provisional I/O before closing failed attempts. */
internal suspend fun admitConnection(
    localPeer: PeerId,
    protocol: IProtocolControl?,
    pool: ConnectionLeasePool,
    lifecycle: CoreSessionLifecycle?,
    wire: ITransportConnection,
    expectedPeer: PeerId?,
    generation: ExecutionGeneration,
    incoming: Boolean,
    invitationPresentation: String? = null,
    sasMode: ProtocolAuthorizationMode? = null,
    pakeMode: ProtocolAuthorizationMode? = null,
    pakeParameters: ByteArray? = null,
    pakeSecret: PakeSecretCode? = null,
): ProtocolSessionOwner {
    val copiedSecret = pakeSecret?.useBytes { it.copyOf() }
    val binding = ProtocolAdmissionBinding(localPeer, expectedPeer, wire.id, generation, incoming)
    val usage = try {
        ProtocolAdmissionUsage(wire, binding, invitationPresentation, sasMode, pakeMode, pakeParameters, copiedSecret)
    } finally {
        copiedSecret?.let { Arrays.fill(it, 0.toByte()) }
    }
    var admission: IProtocolAdmissionLease? = null
    var registered: ConnectionLeasePool.ConnectionOwner? = null
    var opened: ProtocolSessionOwner? = null
    try {
        val profile = requireAdmission(protocol, incoming || invitationPresentation != null)
        currentCoroutineContext().ensureActive()
        val owner = lifecycle ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
        val evidence = profile.admit(binding, usage)
        require(evidence.binding == binding) { "Foreign admission handle grants no release authority" }
        admission = evidence
        currentCoroutineContext().ensureActive()
        require(evidence.binding == binding && evidence.isCurrent && PeerId.tryParse(evidence.verifiedPeer.value) != null &&
            evidence.verifiedPeer.value.none(Char::isISOControl) && evidence.verifiedPeer != localPeer &&
            (expectedPeer == null || evidence.verifiedPeer == expectedPeer)) { "Protocol admission identity/binding mismatch" }
        usage.quiesce()
        currentCoroutineContext().ensureActive()
        check(evidence.isCurrent) { "Protocol admission revoked before binding" }
        val connection = pool.register(evidence.verifiedPeer, wire)
        registered = connection
        val session = owner.open(connection, evidence.verifiedPeer, evidence::bindSession)
        opened = session
        evidence.close()
        admission = null
        return session
    } catch (opening: Throwable) {
        withContext(NonCancellable) {
            val failures = mutableListOf<Throwable>(opening)
            try { usage.quiesce() } catch (error: Throwable) { failures.add(error) }
            admission?.let { try { it.close() } catch (error: Throwable) { failures.add(error) } }
            try {
                if (opened != null) opened.close()
                else if (registered != null) registered.revoke(PluginFailure(PluginFailureCode.Unavailable, "Protocol admission failed"))
                else wire.close()
            } catch (error: Throwable) { failures.add(error) }
            if (failures.size > 1) throw CoreSessionCleanupException(failures)
        }
        throw opening
    }
}
