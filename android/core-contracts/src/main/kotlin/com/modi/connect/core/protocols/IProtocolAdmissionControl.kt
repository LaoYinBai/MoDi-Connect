package com.modi.connect.core.protocols

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.flow.Flow

/** Authorized physical attempt before authenticated remote identity or Session exists. ExpectedPeer is only a constraint. */
data class ProtocolAdmissionBinding(val localPeer: PeerId, val expectedPeer: PeerId?, val connectionId: ConnectionId,
    val attemptGeneration: ExecutionGeneration, val incoming: Boolean)

/** Exclusive provisional I/O without Session or physical-close authority. Must drain before bindSession. */
interface IProtocolAdmissionUsage : IHostControl {
    val binding: ProtocolAdmissionBinding
    val descriptor: TransportProviderDescriptor
    val isActive: Boolean
    suspend fun send(bytes: ByteArray): TransportSendReceipt
    fun receive(): Flow<ByteArray>
}
/** The confirmed invitation is available only during its provisional admission. */
interface IProtocolInvitationAdmissionUsage : IProtocolAdmissionUsage {
    fun getInvitationPresentation(): String?
}
/** Explicit SAS pairing mode selected by the local owner for this provisional attempt only. */
interface IProtocolSasAdmissionUsage : IProtocolAdmissionUsage {
    fun getSasAuthorizationMode(): ProtocolAuthorizationMode?
}
/** Explicit PAKE prover parameters and borrowed secret for this provisional attempt only. */
interface IProtocolPakeAdmissionUsage : IProtocolAdmissionUsage {
    fun getPakeAuthorizationMode(): ProtocolAuthorizationMode?
    fun getPakeParameters(): ByteArray?
    fun usePakeSecret(operation: (ByteArray) -> Boolean): Boolean
}
/** Optional approved-binary native profile; never resolved as a public plugin service. */
interface IProtocolAdmissionControl : IHostControl {
    suspend fun admit(binding: ProtocolAdmissionBinding, usage: IProtocolAdmissionUsage): IProtocolAdmissionLease
}
interface IProtocolAdmissionLease : IHostControl {
    val binding: ProtocolAdmissionBinding
    val verifiedPeer: PeerId
    val isCurrent: Boolean
    /** One-shot, after provisional I/O drains. Success transfers internal approved state to the returned Session;
     * failure retains it here. No app-side serialization/cryptographic algorithm is implied. */
    suspend fun bindSession(binding: ProtocolSessionBinding, usage: IProtocolConnectionUsage): IProtocolSessionLease
    /** Drains provisional work only; must not close a successfully bound Session or its I/O. */
    suspend fun close()
}
