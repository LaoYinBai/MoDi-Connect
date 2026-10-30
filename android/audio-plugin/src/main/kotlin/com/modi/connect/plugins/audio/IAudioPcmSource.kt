package com.modi.connect.plugins.audio

import kotlinx.coroutines.flow.Flow

/** Instance-bound capture service. Its usage lease owns native capture and releases only
 * that usage after collection has stopped. Collection must observe cancellation; a platform
 * adapter unable to stop must leave cleanup pending/failed, never report a false stop.
 * No transport, protocol, global device close or permission bypass is exposed here.
 */
interface IAudioPcmSource {
    fun frames(): Flow<ByteArray>
}
