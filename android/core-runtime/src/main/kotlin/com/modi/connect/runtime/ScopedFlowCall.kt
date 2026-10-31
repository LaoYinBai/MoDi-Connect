package com.modi.connect.runtime

import kotlinx.coroutines.*
import kotlinx.coroutines.flow.*
import java.lang.reflect.InvocationTargetException
import java.lang.reflect.Method

/** One scope per cold collection; cancellation/cleanup does not belong to other collectors. */
internal object ScopedFlowCall {
    fun create(target: Any, method: Method, arguments: Array<out Any?>, enter: () -> AutoCloseable,
        check: () -> Unit, stopping: Deferred<Unit>, cleanupFailed: (Throwable) -> Unit): Flow<Any?> {
        val captured = arguments.copyOf()
        return flow {
            val call = enter()
            var cancellation: DisposableHandle? = null
            try {
                coroutineScope {
                    cancellation = stopping.invokeOnCompletion { cancel() }
                    @Suppress("UNCHECKED_CAST")
                    val source = try { method.invoke(target, *captured) as Flow<Any?> }
                    catch (error: InvocationTargetException) { throw error.targetException }
                    source.collect { check(); emit(it) }
                }
            } catch (error: OwnedCleanupException) {
                cleanupFailed(error); throw error
            } finally {
                cancellation?.dispose(); call.close()
            }
        }
    }
}
