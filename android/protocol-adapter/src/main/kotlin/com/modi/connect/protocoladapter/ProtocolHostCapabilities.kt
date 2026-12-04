package com.modi.connect.protocoladapter

import com.modi.connect.core.channels.ChannelFlowDirection
import com.modi.connect.core.connectivity.ChannelId
import com.modi.connect.core.plugins.CapabilityId
import com.modi.connect.core.plugins.ProvidedService
import com.modi.connect.core.protocols.ProtocolCapabilityUnavailableException
import java.nio.ByteBuffer
import java.nio.ByteOrder

internal object ProtocolHostCapabilities {
    const val AUDIO_SERVICE = "modi.audio"
    const val AUDIO_SEND = "business.audio.send"
    const val AUDIO_RECEIVE = "business.audio.receive"
    const val AUDIO_VERSION = "0.1.0"
    const val COMPANION_SERVICE = "plugin.install-coordination"
    const val COMPANION_VERSION = "0.1.0"
    const val COMPANION_PURPOSE = "companion.control"

    data class WireChannelSpec(
        val service: String,
        val version: String,
        val purpose: String,
        val directions: Byte,
        val proposes: Boolean,
    )

    fun resolveWireChannel(
        purpose: CapabilityId,
        channel: ChannelId,
        direction: ChannelFlowDirection,
        incoming: Boolean,
        localCapabilities: List<ProvidedService>,
        peerCapabilities: List<ProvidedService>,
    ): WireChannelSpec {
        val txMask = (if (incoming) 2 else 1).toByte()
        val rxMask = (if (incoming) 1 else 2).toByte()
        if (purpose.value == AUDIO_SEND) {
            if (channel.value != "audio/primary" || direction != ChannelFlowDirection.SendOnly)
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_HOST")
            if (localCapabilities.none { it.capabilityId.value == AUDIO_SEND && it.contractVersion == AUDIO_VERSION } ||
                peerCapabilities.none { it.capabilityId.value == AUDIO_RECEIVE && it.contractVersion == AUDIO_VERSION })
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY")
            return WireChannelSpec(AUDIO_SERVICE, AUDIO_VERSION, "audio.primary", txMask, proposes = true)
        }
        if (purpose.value == AUDIO_RECEIVE) {
            if (channel.value != "audio/primary" || direction != ChannelFlowDirection.ReceiveOnly)
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_HOST")
            if (localCapabilities.none { it.capabilityId.value == AUDIO_RECEIVE && it.contractVersion == AUDIO_VERSION })
                throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY")
            return WireChannelSpec(AUDIO_SERVICE, AUDIO_VERSION, "audio.primary", rxMask, proposes = false)
        }
        if (purpose.value == AUDIO_SERVICE || purpose.value == COMPANION_SERVICE)
            throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_RESERVED_NATIVE_SERVICE")

        val local = localCapabilities.singleOrNull { it.capabilityId == purpose }
            ?: throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY")
        val wireDirections: Byte = when (direction) {
            ChannelFlowDirection.SendOnly -> txMask
            ChannelFlowDirection.ReceiveOnly -> rxMask
            ChannelFlowDirection.Duplex -> 3
        }
        val proposes = when (direction) {
            ChannelFlowDirection.SendOnly -> true
            ChannelFlowDirection.ReceiveOnly -> false
            ChannelFlowDirection.Duplex -> !incoming
        }
        if (proposes && peerCapabilities.none { it.capabilityId == purpose && it.contractVersion == local.contractVersion })
            throw ProtocolCapabilityUnavailableException("APPROVED_PROTOCOL_MISSING_CHANNEL_CAPABILITY")
        return WireChannelSpec(purpose.value, local.contractVersion, channel.value, wireDirections, proposes)
    }

    fun encode(capabilities: List<ProvidedService>, revision: Long, incoming: Boolean): ByteArray {
        require(revision > 0 && capabilities.size <= 64)
        require(capabilities.map { it.capabilityId }.toSet().size == capabilities.size)
        var audioDirections = 0
        var hasCompanion = false
        val entries = capabilities.map { item ->
            val service = item.capabilityId.value
            require(service != AUDIO_SERVICE && CapabilityId.tryParse(service) != null)
            if (service == COMPANION_SERVICE) {
                require(item.contractVersion == COMPANION_VERSION) { "Invalid native companion service version" }
                hasCompanion = true
            }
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
        if (!hasCompanion)
            entries.add(Entry(COMPANION_SERVICE, identifier(COMPANION_SERVICE), identifier(COMPANION_VERSION), 3))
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
