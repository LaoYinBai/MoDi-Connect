package com.modi.connect.core.connectivity

private const val MAX_IDENTIFIER_LENGTH = 128

@JvmInline
value class PeerId private constructor(val value: String) {
    override fun toString(): String = value

    companion object {
        fun parse(value: String): PeerId = tryParse(value)
            ?: throw IllegalArgumentException("PeerId must be a non-empty opaque identifier")

        fun tryParse(value: String?): PeerId? = value
            ?.takeIf { it.isNotBlank() && it.length <= MAX_IDENTIFIER_LENGTH && it == it.trim() }
            ?.let(::PeerId)
    }
}

@JvmInline
value class SessionId private constructor(val value: String) {
    override fun toString(): String = value

    companion object {
        fun parse(value: String): SessionId = tryParse(value)
            ?: throw IllegalArgumentException("SessionId must be a non-empty opaque identifier")

        fun tryParse(value: String?): SessionId? = value
            ?.takeIf { it.isNotBlank() && it.length <= MAX_IDENTIFIER_LENGTH && it == it.trim() }
            ?.let(::SessionId)
    }
}

@JvmInline
value class ChannelId private constructor(val value: String) {
    override fun toString(): String = value

    companion object {
        private val pattern = Regex("^[a-z0-9][a-z0-9._-]*(/[a-z0-9][a-z0-9._-]*)*$")

        fun parse(value: String): ChannelId = tryParse(value)
            ?: throw IllegalArgumentException("ChannelId must be a canonical lowercase path")

        fun tryParse(value: String?): ChannelId? = value
            ?.takeIf { it.length <= MAX_IDENTIFIER_LENGTH && pattern.matches(it) }
            ?.let(::ChannelId)
    }
}

