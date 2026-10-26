package com.modi.connect.core.plugins

internal object CanonicalPluginIdentifier {
    private val pattern = Regex("^[a-z0-9]+(?:[._-][a-z0-9]+)*$")

    fun isValid(value: String?): Boolean =
        value != null && value.length in 1..128 && pattern.matches(value)
}
