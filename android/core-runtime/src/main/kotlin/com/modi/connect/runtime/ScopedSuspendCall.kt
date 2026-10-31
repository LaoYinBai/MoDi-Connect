package com.modi.connect.runtime

import kotlinx.coroutines.*
import java.lang.reflect.InvocationTargetException
import java.lang.reflect.Method
import java.util.concurrent.atomic.AtomicBoolean
import kotlin.coroutines.Continuation
import kotlin.coroutines.intrinsics.COROUTINE_SUSPENDED

/** One entered call, retained through the actual suspend completion, independent of cleanup waiters. */
internal object ScopedSuspendCall {
    @Suppress("UNCHECKED_CAST")
    fun invoke(target: Any, method: Method, arguments: Array<out Any?>, enter: () -> AutoCloseable,
        check: () -> Unit, stopping: Deferred<Unit>): Any? {
        val original = arguments.last() as Continuation<Any?>
        val call = enter()
        val bridge = CallContinuation(original, call, check)
        bridge.ownerCancellation = stopping.invokeOnCompletion { bridge.job.cancel() }
        val forwarded = arguments.copyOf() as Array<Any?>
        forwarded[forwarded.lastIndex] = bridge
        return try {
            val result = method.invoke(target, *forwarded)
            if (result === COROUTINE_SUSPENDED) result else bridge.immediate(result)
        } catch (error: InvocationTargetException) {
            // A failed suspension is resumed rather than leaked through Java Proxy's checked-exception wrapper.
            bridge.resumeWith(Result.failure(error.targetException)); COROUTINE_SUSPENDED
        } catch (error: Throwable) {
            bridge.close(); throw error
        }
    }

    private class CallContinuation(val original: Continuation<Any?>, val call: AutoCloseable,
        val check: () -> Unit) : Continuation<Any?> {
        val job = Job(original.context[Job])
        override val context = original.context + job
        var ownerCancellation: DisposableHandle? = null
        private val completed = AtomicBoolean()
        override fun resumeWith(result: Result<Any?>) {
            if (!completed.compareAndSet(false, true)) return
            val guarded = result.mapCatching { check(); it }
            cleanup()
            original.resumeWith(guarded)
        }
        fun immediate(value: Any?): Any? {
            check(completed.compareAndSet(false, true)) { "Service completed twice" }
            try { check(); return value } finally { cleanup() }
        }
        fun close() { if (completed.compareAndSet(false, true)) cleanup() }
        private fun cleanup() {
            job.complete()
            // A service may have launched children in the supplied context before returning.
            // Keep the scope's cancellation registration and call lease until those children terminate.
            job.invokeOnCompletion { ownerCancellation?.dispose(); call.close() }
        }
    }
}
