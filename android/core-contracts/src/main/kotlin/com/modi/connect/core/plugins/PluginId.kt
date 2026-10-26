package com.modi.connect.core.plugins

/** Stable syntax only: parsing never grants trust, core status, or permissions. */
@JvmInline
value class PluginId private constructor(val value: String) {
    override fun toString(): String = value

    companion object {
        fun parse(value: String): PluginId = tryParse(value)
            ?: throw IllegalArgumentException("Plugin ID must be a canonical lowercase identifier")

        fun tryParse(value: String?): PluginId? = value
            ?.takeIf(CanonicalPluginIdentifier::isValid)
            ?.let(::PluginId)
    }
}
