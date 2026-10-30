package com.modi.connect.sessions

import kotlinx.coroutines.*

/** Session-owner retention, not UI state. No terminal eviction that could reset an intent's five-attempt budget. */
class RecoveryRegistry {
    private val gate = Any()
    private val episodes = linkedMapOf<RecoveryTarget, RecoveryOperation>()
    private var closing: Deferred<Unit>? = null
    fun getOrCreate(target: RecoveryTarget, create: (RecoveryTarget) -> RecoveryOperation): RecoveryOperation = synchronized(gate) {
        check(closing == null) { "Recovery owner stopped" }
        episodes[target] ?: run {
            check(episodes.size < 128) { "Recovery episode budget exceeded" }
            val operation = create(target); check(operation.target == target) { "Recovery factory returned another scope" }
            operation.also { episodes[target] = it }
        }
    }
    suspend fun close() {
        val operation = synchronized(gate) {
            closing ?: run {
                val owned = episodes.values.toList(); val cleanup = SupervisorJob()
                CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        val failures = supervisorScope { owned.map { episode -> async { runCatching { episode.stop() }.exceptionOrNull() } }.awaitAll().filterNotNull() }
                        if (failures.isNotEmpty()) throw IllegalStateException("Recovery owner cleanup incomplete", failures.first()).also { failure -> failures.drop(1).forEach(failure::addSuppressed) }
                    } finally { cleanup.complete() }
                }.also { closing = it }
            }
        }
        operation.start(); operation.await()
    }
}
