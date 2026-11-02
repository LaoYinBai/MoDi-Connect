package com.modi.connect.core.channels

import com.modi.connect.core.plugins.CapabilityId
import java.util.Collections

data class ChannelProperty(val name: String, val value: String)
/** Immutable normalized per-Channel application metadata. No wire/serialization, identity or code semantics. */
class ChannelProperties(values: List<ChannelProperty>) {
    val values: List<ChannelProperty>
    init {
        require(values.size <= 64 && values.map { it.name }.distinct().size == values.size &&
            values.all { CapabilityId.tryParse(it.name) != null && it.value.length <= 2048 } &&
            values.sumOf { it.name.toByteArray(Charsets.UTF_8).size + it.value.toByteArray(Charsets.UTF_8).size } <= 16384) { "Invalid Channel properties" }
        this.values = Collections.unmodifiableList(values.sortedBy { it.name })
    }
}
