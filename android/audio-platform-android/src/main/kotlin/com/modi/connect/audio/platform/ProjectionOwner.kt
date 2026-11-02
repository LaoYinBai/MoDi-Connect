package com.modi.connect.audio.platform

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import java.util.UUID
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicReference

/** Native platform port only; not an SDK capability or malicious-code isolation guarantee. */
interface IProjectionHandle {
    fun register(onStopped: () -> Unit)
    fun unregister()
    fun stop()
}
internal interface IAndroidProjectionHandle : IProjectionHandle {
    val projection: android.media.projection.MediaProjection
}
enum class ProjectionState { Initializing, Active, Closing, Closed, Failed }

/** One immutable native owner. No replacement/global projection; caller's wait cancellation never proves release. */
class ProjectionOwner private constructor(private val handle: IProjectionHandle, val owner: BusinessInstanceId, val generation: ExecutionGeneration) {
    init { require(owner.value != UUID(0, 0) && generation.value > 0) }
    private val phase = AtomicReference(ProjectionState.Initializing)
    val state: ProjectionState get() = phase.get()
    internal fun ensureAudioBinding(request: BusinessInstanceRequest) {
        require(request.id == owner && request.generation == generation) { "Projection audio owner/generation mismatch" }
        check(state == ProjectionState.Active) { "Projection is not active" }
    }
    internal fun androidProjection(request: BusinessInstanceRequest): android.media.projection.MediaProjection {
        ensureAudioBinding(request)
        return (handle as? IAndroidProjectionHandle)?.projection ?: throw UnsupportedOperationException("No native projection in this handle")
    }
    /** Native resource signal only; observing it does not stop another usage or grant consent. */
    suspend fun awaitStopped() { stopped.await() }
    private val initializationStarted = AtomicBoolean(false)
    private val initialized = CompletableDeferred<Unit>()
    private val stopped = CompletableDeferred<Unit>()
    private val gate = Any()
    private var initializationFailure: Exception? = null
    private var closing: Deferred<Unit>? = null
    private fun initialize() {
        check(initializationStarted.compareAndSet(false, true)) { "Projection observer already initialized" }
        try {
            handle.register { phase.set(ProjectionState.Closed); stopped.complete(Unit) }
            phase.compareAndSet(ProjectionState.Initializing, ProjectionState.Active)
        } catch (error: Exception) { initializationFailure = error; phase.set(ProjectionState.Failed); throw error }
        finally { initialized.complete(Unit) }
    }
    suspend fun close() {
        val operation = synchronized(gate) {
            closing ?: run {
                val cleanup = SupervisorJob()
                CoroutineScope(cleanup + Dispatchers.IO).async(start = CoroutineStart.LAZY) {
                    try {
                        initialized.await()
                        if (!stopped.isCompleted) {
                            phase.set(ProjectionState.Closing); handle.stop()
                            if (initializationFailure != null && !stopped.isCompleted)
                                throw IllegalStateException("Projection callback unavailable; native release unconfirmed", initializationFailure)
                        }
                        stopped.await(); handle.unregister(); phase.set(ProjectionState.Closed)
                    } catch (error: Exception) { if (!stopped.isCompleted) phase.set(ProjectionState.Failed); throw error }
                    finally { cleanup.complete() }
                }.also { closing = it }
            }
        }
        operation.start(); operation.await()
    }
    companion object {
        /** Register the holder before acquiring native resources so scope closure cannot lose a late result. */
        suspend fun acquireHandle(resources: IResourceScope, owner: BusinessInstanceId, generation: ExecutionGeneration, create: () -> IProjectionHandle): ProjectionOwner {
            currentCoroutineContext().ensureActive(); require(owner.value != UUID(0, 0) && generation.value > 0)
            val holder = CompletableDeferred<ProjectionOwner?>(); resources.defer { holder.await()?.close() }
            var lease: ProjectionOwner? = null
            try {
                lease = ProjectionOwner(create(), owner, generation); holder.complete(lease); lease.initialize()
                currentCoroutineContext().ensureActive()
                check(lease.state == ProjectionState.Active) { "Projection revoked during acquisition" }
                return lease
            } catch (error: Exception) {
                holder.complete(lease)
                withContext(NonCancellable) { try { lease?.close() } catch (cleanup: Exception) { error.addSuppressed(cleanup) } }
                throw error
            }
        }
    }
}
