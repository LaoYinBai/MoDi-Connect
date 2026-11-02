package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import com.modi.connect.runtime.PluginVersionRange
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.collect
import kotlinx.coroutines.sync.Mutex
import kotlinx.coroutines.sync.withLock
import java.util.UUID

/** Application coordination only; protocol owns wire/authentication and existing manager owns consent/install. */
class PluginCompanionExchange(private val manager: PluginCompanionCoordinator, private val authenticated: (ProtocolSessionBinding) -> Boolean,
    private val pollMillis: Long = 1000) {
    private val gate = Any(); private val routes = mutableMapOf<ProtocolSessionBinding, Route>(); private var closing = false
    suspend fun attach(binding: ProtocolSessionBinding, protocol: IProtocolCompanionSession, resources: IResourceScope) {
        require(protocol.binding == binding && authenticated(binding) && pollMillis in 1..60000)
        val route = synchronized(gate) {
            check(!closing && routes.size < 128 && binding !in routes)
            Route(binding, protocol, resources.createChild()).also { routes[binding] = it }
        }
        try {
            resources.defer { closeRoute(binding) }
            route.scope.resources.launch { receive(route) }
            route.scope.resources.launch { publishChanges(route) }
        } catch (error: Throwable) { withContext(NonCancellable) { closeRoute(binding) }; throw error }
    }
    private fun current(route: Route): Boolean { val available = synchronized(gate) { !closing && !route.closing && route.failure == null }; return available && authenticated(route.binding) }
    private fun requireRoute(binding: ProtocolSessionBinding): Route {
        val route = synchronized(gate) { routes[binding] }; return route?.takeIf(::current) ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
    }
    private fun failed(route: Route, error: Throwable) { synchronized(gate) { route.failure = error.javaClass.simpleName } }
    fun getFailure(binding: ProtocolSessionBinding): String? = synchronized(gate) { routes[binding]?.failure }
    private suspend fun receive(route: Route) {
        try {
            route.protocol.receiveEvents().collect { message ->
                if (!current(route)) return@collect
                require(message.binding == route.binding) { "Foreign companion binding" }
                when (message) {
                    is ProtocolCompanionRequest -> {
                        validate(message)
                        manager.receive(message.requestId, route.binding, message.pluginId, message.source, message.requirements)
                    }
                    is ProtocolCompanionDecision -> synchronized(gate) {
                        require(message.requestId in route.outgoing) { "Uncorrelated companion decision" }; route.remote[message.requestId] = message
                    }
                }
            }
            if (current(route)) failed(route, java.io.EOFException("Companion stream ended"))
        } catch (error: CancellationException) { if (currentCoroutineContext().isActive) failed(route, error) }
        catch (error: Throwable) { failed(route, error) }
    }
    private suspend fun publishChanges(route: Route) {
        try {
            while (current(route)) {
                for (snapshot in manager.getSnapshots()) {
                    if (snapshot.binding != route.binding) continue
                    val changed = synchronized(gate) { route.sent[snapshot.requestId] != snapshot.phase }
                    if (!changed) continue
                    route.send.withLock {
                        if (!current(route)) return
                        route.protocol.sendDecision(ProtocolCompanionDecision(route.binding, snapshot.requestId, snapshot.phase))
                        synchronized(gate) { route.sent[snapshot.requestId] = snapshot.phase }
                    }
                }
                delay(pollMillis)
            }
        } catch (error: CancellationException) { if (currentCoroutineContext().isActive) failed(route, error) }
        catch (error: Throwable) { failed(route, error) }
    }
    private fun validate(request: ProtocolCompanionRequest) {
        val source = PluginSource.parse(request.source)
        require(source.kind != PluginSourceKind.LocalFile && request.requestId != UUID(0, 0) && request.requirements.size in 1..32 &&
            request.requirements.all { it.companionPlugin == request.pluginId && PluginVersionRange.isValidRange(it.contractRange) }) { "Invalid companion proposal" }
    }
    suspend fun sendRequest(request: ProtocolCompanionRequest) {
        validate(request); val route = requireRoute(request.binding)
        val captured = ProtocolCompanionRequest(request.binding, request.requestId, request.pluginId, PluginSource.parse(request.source).identity, request.requirements)
        synchronized(gate) {
            check(request.requestId !in route.outgoing && route.outgoing.size < 32) { "Duplicate or exhausted request scope" }
            route.outgoing[request.requestId] = captured // Keep ID after ambiguous send failure; no automatic replay.
        }
        val call = route.scope.resources.createChild(); var failure: Throwable? = null
        try {
            val work = call.resources.launch {
                try { route.send.withLock { requireRoute(request.binding); route.protocol.sendRequest(captured) } }
                catch (error: Throwable) { failure = error }
            }
            work.awaitCompletion(); failure?.let { throw it }
        } finally { withContext(NonCancellable) { call.release() } }
    }
    fun getRemoteDecisions(binding: ProtocolSessionBinding): List<ProtocolCompanionDecision> {
        val route = requireRoute(binding); return synchronized(gate) { java.util.Collections.unmodifiableList(route.remote.values.toList()) }
    }
    private fun operation(body: suspend () -> Unit): Deferred<Unit> {
        val root = SupervisorJob(); return CoroutineScope(root + Dispatchers.Default).async(start = CoroutineStart.LAZY) { try { body() } finally { root.complete() } }
    }
    suspend fun closeRoute(binding: ProtocolSessionBinding) {
        val stop = synchronized(gate) {
            val route = routes[binding] ?: return
            route.closing = true
            route.stop ?: operation {
                route.scope.release()
                synchronized(gate) { if (routes[binding] === route) routes.remove(binding) }; Unit
            }.also { route.stop = it; it.start() }
        }
        stop.start(); stop.await()
    }
    suspend fun shutdown() {
        val bindings = synchronized(gate) { closing = true; routes.keys.toList() }
        supervisorScope {
            val all = bindings.map { async { closeRoute(it) } }; val errors = mutableListOf<Throwable>()
            for (task in all) try { task.await() } catch (error: Throwable) { errors.add(error) }
            if (errors.isNotEmpty()) throw IllegalStateException("Companion route cleanup incomplete", errors.first()).also { e -> errors.drop(1).forEach(e::addSuppressed) }
        }
    }
    private class Route(val binding: ProtocolSessionBinding, val protocol: IProtocolCompanionSession, val scope: IChildResourceScope) {
        val send = Mutex(); val outgoing = mutableMapOf<UUID, ProtocolCompanionRequest>(); val remote = mutableMapOf<UUID, ProtocolCompanionDecision>()
        val sent = mutableMapOf<UUID, PluginCompanionPhase>(); var closing = false; var failure: String? = null; var stop: Deferred<Unit>? = null
    }
}
