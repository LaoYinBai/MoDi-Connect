package com.modi.connect.protocoladapter

import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.ProvidedService
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal object ProtocolHostCapabilities {
    const val AUDIO_SERVICE = "modi.audio"
    const val AUDIO_SEND = "business.audio.send"
    const val AUDIO_RECEIVE = "business.audio.receive"
    const val AUDIO_VERSION = "0.1.0"

    fun encode(capabilities: List<ProvidedService>, revision: Long, incoming: Boolean): ByteArray {
        require(revision > 0 && capabilities.size <= 64)
        require(capabilities.map { it.capabilityId }.toSet().size == capabilities.size)
        var audioDirections = 0
        val entries = capabilities.map { item ->
            val service = item.capabilityId.value
            require(service != AUDIO_SERVICE && CapabilityId.tryParse(service) != null)
            val directions = when (service) {
                AUDIO_SEND -> if (incoming) 2 else 1
                AUDIO_RECEIVE -> if (incoming) 1 else 2
                else -> 3
            }
            if (item.contractVersion == AUDIO_VERSION && service in setOf(AUDIO_SEND, AUDIO_RECEIVE))
                audioDirections = audioDirections or directions
            Entry(service, identifier(service), identifier(item.contractVersion), directions.toByte())
        }.toMutableList()
        if (audioDirections != 0)
            entries.add(Entry(AUDIO_SERVICE, identifier(AUDIO_SERVICE), identifier(AUDIO_VERSION), audioDirections.toByte()))
        require(entries.size <= 64)
        entries.sortBy { it.name }
        val size = 2 + entries.sumOf { 10 + it.service.size + it.version.size }
        val body = ByteBuffer.allocate(10 + size).order(ByteOrder.LITTLE_ENDIAN)
        body.putLong(revision).putShort(size.toShort()).putShort(entries.size.toShort())
        entries.forEach { entry ->
            body.putShort(entry.service.size.toShort()).put(entry.service)
            body.putShort(entry.version.size.toShort()).put(entry.version)
            body.put(entry.directions).put(1).putInt(4096)
        }
        return body.array()
    }

    private fun identifier(value: String): ByteArray =
        value.encodeToByteArray(throwOnInvalidSequence = true).also {
            require(it.size in 1..128 && value.none(Char::isISOControl))
        }

    private class Entry(val name: String, val service: ByteArray, val version: ByteArray, val directions: Byte)
}
