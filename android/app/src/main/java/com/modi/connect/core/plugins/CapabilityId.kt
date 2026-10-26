package com.modi.connect.core.plugins

/** Public capability identity, not an authorization decision. */
@JvmInline
value class CapabilityId private constructor(val value: String) {
    override fun toString(): String = value

    companion object {
        fun parse(value: String): CapabilityId = tryParse(value)
            ?: throw IllegalArgumentException("Capability ID must be canonical")

        fun tryParse(value: String?): CapabilityId? = value
            ?.takeIf(CanonicalPluginIdentifier::isValid)
            ?.let(::CapabilityId)
    }
}
