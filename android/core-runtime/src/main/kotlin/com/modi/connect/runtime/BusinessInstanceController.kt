package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import java.util.UUID
import kotlinx.coroutines.*

/** Authoritative lifecycle for one business owner; plugin snapshots cannot overwrite it. */
class BusinessInstanceController(
    private val plugin: IBusinessPlugin,
    id: BusinessInstanceId,
    scope: BusinessScope,
    private val services: (BusinessInstanceRequest, IResourceScope) -> IServiceResolver,
) {
    init { require(id.value != UUID(0, 0)) { "An initialized business ID is required" } }
    private val gate = Any()
    @Volatile var snapshot = BusinessInstanceSnapshot(id, scope, ExecutionGeneration.from(1), BusinessInstanceState.Created)
        private set
    private var startedBefore = false
    private var releaseRequested = false
    private var releasing: Deferred<Unit>? = null
    private var resources: OwnedResourceScope? = null
    private var instance: IBusinessInstance? = null
    private var starting: Deferred<Unit>? = null
    private var stopping: Deferred<Unit>? = null
    private var instanceStop: Deferred<Unit>? = null

    /** Caller only awaits. Cancelling an actual startup is an explicit stop operation. */
    suspend fun start() {
        val start = synchronized(gate) {
            check(!releaseRequested) { "Business handle is retired" }
            if (snapshot.state == BusinessInstanceState.Starting || snapshot.state == BusinessInstanceState.Running) starting!!
            else {
                check(snapshot.state == BusinessInstanceState.Created || snapshot.state == BusinessInstanceState.Stopped) {
                    "Prior lifecycle has not stopped successfully"
                }
                val generation = if (startedBefore) snapshot.generation.next() else snapshot.generation
                startedBefore = true
                snapshot = snapshot.copy(generation = generation, state = BusinessInstanceState.Starting, failure = null)
                instance = null; stopping = null; instanceStop = null
                val owned = OwnedResourceScope()
                resources = owned
                val request = BusinessInstanceRequest(snapshot.id, snapshot.scope, generation)
                owned.workFaulted = { error -> ownedWorkFailed(request, owned, error) }
                operation { startCore(request, owned) }.also { starting = it }
            }
        }
        start.start()
        start.await()
    }

    /** Cancellation only leaves this wait, not the retained independent stop operation. */
    suspend fun stop() {
        val stop = requestStopOperation()
        stop.start()
        stop.await()
    }

    /** Final native-owner retirement. Cancelled wait cannot abandon the retained cleanup operation. */
    suspend fun release() {
        val task = synchronized(gate) {
            releaseRequested = true
            releasing ?: operation { stop(); synchronized(gate) { snapshot = snapshot.copy(state = BusinessInstanceState.Released) } }.also { releasing = it }
        }
        task.start(); task.await()
    }

    private fun requestStopOperation(): Deferred<Unit> = synchronized(gate) {
        stopping ?: run {
            snapshot = snapshot.copy(state = BusinessInstanceState.Stopping)
            operation { stopCore() }.also { stopping = it }
        }
    }

    private suspend fun startCore(request: BusinessInstanceRequest, owned: OwnedResourceScope) {
        try {
            currentCoroutineContext().ensureActive()
            val context = BusinessContext(request, owned, services(request, owned))
            val created = plugin.createInstance(context)
            synchronized(gate) { instance = created }
            val claim = created.snapshot
            check(claim.id == request.id && claim.scope == request.scope && claim.generation == request.generation) {
                "Plugin returned another business owner"
            }
            currentCoroutineContext().ensureActive()
            created.start()
            currentCoroutineContext().ensureActive()
            synchronized(gate) {
                if (snapshot.state != BusinessInstanceState.Starting || snapshot.generation != request.generation)
                    throw CancellationException("Generation is no longer starting")
                snapshot = snapshot.copy(state = BusinessInstanceState.Running)
            }
        } catch (error: Exception) {
            withContext(NonCancellable) {
                val errors = cleanup(owned)
                synchronized(gate) {
                    if (snapshot.state != BusinessInstanceState.Stopping) snapshot = snapshot.copy(
                        state = if (errors.isEmpty()) BusinessInstanceState.StartFailed else BusinessInstanceState.StopFailed,
                        failure = snapshot.failure ?: PluginFailure(if (errors.isEmpty()) PluginFailureCode.InternalFailure
                            else PluginFailureCode.CleanupIncomplete, error.javaClass.simpleName))
                }
                if (errors.isNotEmpty()) throw OwnedCleanupException(listOf(error) + errors)
            }
            throw error
        }
    }

    private suspend fun stopCore() {
        val owned = resources
        val errors = mutableListOf<Throwable>()
        try { starting?.cancel() } catch (error: Exception) { errors.add(error) }
        try { owned?.requestStop() } catch (error: Exception) { errors.add(error) }
        // join observes actual completion, even if a plugin ignores cancellation temporarily.
        starting?.join()
        if (owned != null) errors.addAll(cleanup(owned))
        synchronized(gate) {
            snapshot = snapshot.copy(state = if (errors.isEmpty()) BusinessInstanceState.Stopped else BusinessInstanceState.StopFailed,
                failure = if (errors.isEmpty()) snapshot.failure else PluginFailure(PluginFailureCode.CleanupIncomplete, "Owned cleanup failed"))
        }
        if (errors.isNotEmpty()) throw OwnedCleanupException(errors.toList())
    }

    private suspend fun cleanup(owned: OwnedResourceScope): List<Throwable> {
        val errors = mutableListOf<Throwable>()
        try { owned.requestStop() } catch (error: Exception) { errors.add(error) }
        val stop = synchronized(gate) {
            instanceStop ?: operation { instance?.stop() }.also { instanceStop = it }
        }
        stop.start()
        try { stop.await() } catch (error: Exception) { errors.add(error) }
        try { owned.stop() } catch (error: Exception) { errors.add(error) }
        return errors
    }

    private fun ownedWorkFailed(request: BusinessInstanceRequest, owned: OwnedResourceScope, error: Throwable) {
        synchronized(gate) {
            if (resources !== owned || snapshot.generation != request.generation ||
                (snapshot.state != BusinessInstanceState.Starting && snapshot.state != BusinessInstanceState.Running)) return
            snapshot = snapshot.copy(failure = PluginFailure(PluginFailureCode.InternalFailure, error.javaClass.simpleName))
        }
        requestStopOperation().start()
    }

    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob()
        return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) { body() }
            .also { it.invokeOnCompletion { root.complete() } }
    }

    private data class BusinessContext(override val request: BusinessInstanceRequest,
        override val resources: IResourceScope, override val services: IServiceResolver) : IBusinessContext
}
