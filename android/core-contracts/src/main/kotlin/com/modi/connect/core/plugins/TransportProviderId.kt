package com.modi.connect.core.plugins

/** Provider identity is open and independent of legacy TransportKind and connection instances. */
@JvmInline
value class TransportProviderId private constructor(val value: String) {
    override fun toString(): String = value

    companion object {
        fun parse(value: String): TransportProviderId = tryParse(value)
            ?: throw IllegalArgumentException("Transport provider ID must be canonical")

        fun tryParse(value: String?): TransportProviderId? = value
            ?.takeIf(CanonicalPluginIdentifier::isValid)
            ?.let(::TransportProviderId)
    }
}
