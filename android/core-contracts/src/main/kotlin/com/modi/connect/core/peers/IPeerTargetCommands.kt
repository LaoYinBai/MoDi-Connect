package com.modi.connect.core.peers

import java.util.UUID

/** Caller-scoped intent only, not trust or connection authorization. Clearing never closes a Session. */
interface IPeerTargetCommands {
    fun confirmTarget(observationId: UUID): UUID
    fun clearTarget(confirmationId: UUID)
}
