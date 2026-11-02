package com.modi.connect.core.protocols

import com.modi.connect.core.plugins.*

/** Native approved Session facet. No registry access. Replaces all local versioned publications, including
 * empty withdrawal. Completion is local processing, not remote acceptance or a business/Channel grant. */
interface IProtocolLocalCapabilities : IHostControl {
    val binding: ProtocolSessionBinding
    suspend fun updateLocalCapabilities(capabilities: List<ProvidedService>)
}
