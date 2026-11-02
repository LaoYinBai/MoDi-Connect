package com.modi.connect.core.transports
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.IHostControl
/** Explicit local invitation preparation only. Provider owns local resources; no remote connect/authentication. */
interface ITransportPreparation : IHostControl {
    suspend fun prepareLocalEndpoints(): List<TransportEndpoint>
}
