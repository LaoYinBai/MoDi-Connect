package com.modi.connect.core.plugins

import java.util.UUID

// Correlation identities only, never security capabilities.
@JvmInline value class PluginInstanceId(val value: UUID) {
    companion object { fun new() = PluginInstanceId(UUID.randomUUID()) }
}
@JvmInline value class BusinessInstanceId(val value: UUID) {
    companion object { fun new() = BusinessInstanceId(UUID.randomUUID()) }
}
@JvmInline value class ConnectionId(val value: UUID) {
    companion object { fun new() = ConnectionId(UUID.randomUUID()) }
}
@JvmInline value class ExecutionGeneration private constructor(val value: Long) {
    fun next() = from(Math.addExact(value, 1))
    companion object {
        fun from(value: Long): ExecutionGeneration {
            require(value > 0) { "Generation must be positive" }
            return ExecutionGeneration(value)
        }
    }
}
