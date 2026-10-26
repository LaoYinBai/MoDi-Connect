package com.modi.connect.core.connectivity

@JvmInline
value class TransportEndpoint private constructor(val value: String) {
    override fun toString(): String = value

    companion object {
        fun parse(value: String): TransportEndpoint {
            require(value.isNotBlank() && value == value.trim() && value.length <= 512) {
                "Transport endpoint must be a non-empty opaque identifier"
            }
            return TransportEndpoint(value)
        }
    }
}

