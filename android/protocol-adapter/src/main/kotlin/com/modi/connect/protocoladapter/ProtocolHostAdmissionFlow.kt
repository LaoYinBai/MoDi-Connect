package com.modi.connect.protocoladapter

/** Pairs one owner's policy decision with the exact commit. Temporary grants stay in memory. */
internal class ProtocolHostAdmissionFlow(
    private val admission: ProtocolHostAdmission,
    private val state: ProtocolHostSessionState,
    private val evaluate: (ProtocolHostAdmission.Request) -> ProtocolHostGrant?,
    private val stage: (ProtocolHostAdmission.Request) -> (() -> Unit)?,
    private val stageTemporary: ((ProtocolHostAdmission.Request) -> (() -> Unit)?)? = null,
) {
    private var evaluated: Pair<ProtocolHostAdmission.Request, ProtocolHostGrant>? = null

    fun complete(output: ByteArray, now: Long): ProtocolHostReceipt {
        val request = admission.read(output)
        if (expired(now, request.deadlineUs)) return ProtocolHostReceipt(admission.decline(request, 3))
        val prepared = request.prepared
        if (prepared == null) {
            if (evaluated != null) return ProtocolHostReceipt(admission.decline(request, 1))
            val proposed = evaluate(request)?.let {
                it.copy(authorization = it.authorization.copyOf(), permissionDigest = it.permissionDigest.copyOf())
            }
            if (proposed == null || expired(now, proposed.deadlineUs))
                return ProtocolHostReceipt(admission.decline(request, 1))
            return ProtocolHostReceipt(admission.approve(request, proposed, now)) { evaluated = request to proposed }
        }

        val decision = evaluated
        evaluated = null
        if (decision == null || !sameEvidence(decision.first, request) || !decision.second.sameAs(prepared) ||
            expired(now, prepared.deadlineUs)
        ) return ProtocolHostReceipt(admission.decline(request, 1))
        val confirm = when {
            request.mode == 1 -> stage(request) ?: return ProtocolHostReceipt(admission.decline(request, 4))
            request.mode == 2 && stageTemporary != null -> stageTemporary.invoke(request) ?: return ProtocolHostReceipt(admission.decline(request, 4))
            else -> null
        }
        return ProtocolHostReceipt(admission.approve(request, prepared, now)) { state.acceptHostCommit(request, confirm) }
    }

    private fun expired(now: Long, deadline: Long) = java.lang.Long.compareUnsigned(now, deadline) >= 0

    private fun sameEvidence(evaluated: ProtocolHostAdmission.Request, prepared: ProtocolHostAdmission.Request) =
        evaluated.operation != prepared.operation && evaluated.entry == prepared.entry && evaluated.mode == prepared.mode &&
            evaluated.identityAlgorithm == prepared.identityAlgorithm &&
            evaluated.logicalSession.contentEquals(prepared.logicalSession) &&
            evaluated.remotePeer.contentEquals(prepared.remotePeer) &&
            evaluated.publicKey.contentEquals(prepared.publicKey) &&
            evaluated.bindingDigest.contentEquals(prepared.bindingDigest) &&
            evaluated.mechanismDigest.contentEquals(prepared.mechanismDigest)
}
