package com.modi.connect.transports.p2p.android
internal class AndroidP2pGroupSnapshot(val ownerIpv4: String?, val isGroupOwner: Boolean, val fingerprint: String)
internal interface IAndroidP2pGroupOperations {
    suspend fun observe(): AndroidP2pGroupSnapshot?
    suspend fun create()
    suspend fun remove()
    fun close()
}

internal class P2pCreateOutcomeUnknownException(cause: Throwable) : IllegalStateException("P2P creation outcome is not terminal", cause)
