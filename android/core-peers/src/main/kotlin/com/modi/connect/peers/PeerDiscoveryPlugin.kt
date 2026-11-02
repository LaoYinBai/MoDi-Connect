package com.modi.connect.peers

import com.modi.connect.core.plugins.*
import com.modi.connect.core.transports.*
import kotlinx.coroutines.*
import java.security.MessageDigest

/** Pure passive observation consumer. Separate source scopes prevent a slow provider blocking its siblings. */
class PeerDiscoveryPlugin(private val directory: PeerDirectory, private val providers: () -> List<TransportProviderDescriptor>,
    private val discover: suspend (TransportProviderId) -> List<TransportObservation>, private val intervalMillis: Long = 2000) : IPlugin {
    private val gate = Any(); private val sources = mutableMapOf<TransportProviderId, Entry>(); private var closing = false; private var watcher: IOwnedWork? = null
    companion object {
        val declaration get() = PluginManifest(PluginId.parse("core.discovery"), "modi.core", "0.1.0", "^0.1.14", roles = listOf(PluginRole.CoreService),
            packageDependencies = listOf("core.peers", "core.transports").map { PackageDependency(PluginId.parse(it), "*") })
    }
    override suspend fun initialize(context: IPluginContext) {
        require(intervalMillis in 1..60000); currentCoroutineContext().ensureActive(); context.resources.defer { release() }
        watcher = context.resources.launch watch@ {
            val ownerContext = currentCoroutineContext()
            while (true) {
                currentCoroutineContext().ensureActive(); val current = providers().take(129).map { it.id }.toSet(); require(current.size <= 128)
                val removed = synchronized(gate) { sources.filterKeys { it !in current }.values.toList() }
                for (entry in removed) stopSource(entry)
                for (id in current) synchronized(gate) {
                    if (!closing && id !in sources) {
                        val source = directory.openSource(id)
                        try {
                            ownerContext.ensureActive()
                            val child = context.resources.createChild(); val entry = Entry(id, source, child); sources[id] = entry
                            child.resources.defer { source.close() }; child.resources.launch { observe(entry) }
                        } catch (_: ResourceScopeStoppedException) { source.close(); return@watch }
                        catch (error: Throwable) { source.close(); ownerContext.ensureActive(); throw error }
                    }
                }
                delay(intervalMillis)
            }
        }
    }
    private suspend fun observe(entry: Entry) {
        var known = emptySet<String>(); var revision = 0L
        while (true) {
            currentCoroutineContext().ensureActive()
            try {
                val observations = discover(entry.id).take(1025); require(observations.size <= 1024); val next = mutableSetOf<String>()
                for (value in observations) {
                    if (value.endpoint.value.isBlank()) continue
                    val key = MessageDigest.getInstance("SHA-256").digest(value.endpoint.value.toByteArray(Charsets.UTF_8)).joinToString("") { "%02x".format(it) }
                    if (!next.add(key)) continue
                    val name = value.displayName?.takeIf { it.length <= 128 && it.none(Char::isISOControl) }
                    entry.source.observe(key, ++revision, value.endpoint, name) // A candidate is never a trusted identity.
                }
                for (key in known - next) entry.source.lost(key, ++revision)
                known = next; synchronized(gate) { entry.failure = null }
            } catch (error: CancellationException) { currentCoroutineContext().ensureActive(); synchronized(gate) { entry.failure = error.javaClass.simpleName } }
            catch (error: Exception) { synchronized(gate) { entry.failure = error.javaClass.simpleName } }
            delay(intervalMillis)
        }
    }
    fun getFailures(): Map<TransportProviderId, String> = synchronized(gate) { sources.values.mapNotNull { entry -> entry.failure?.let { entry.id to it } }.toMap() }
    private suspend fun stopSource(entry: Entry) { entry.scope.release(); synchronized(gate) { if (sources[entry.id] === entry) sources.remove(entry.id) } }
    override suspend fun release() {
        val entries = synchronized(gate) { closing = true; sources.values.toList() }; watcher?.requestCancel()
        watcher?.let { try { it.awaitCompletion() } catch (_: CancellationException) { } }
        supervisorScope { val all = entries.map { async { stopSource(it) } }; val errors = mutableListOf<Throwable>(); for (task in all) try { task.await() } catch (error: Throwable) { errors.add(error) }
            if (errors.isNotEmpty()) throw IllegalStateException("Discovery cleanup incomplete", errors.first()).also { error -> errors.drop(1).forEach(error::addSuppressed) } }
    }
    private class Entry(val id: TransportProviderId, val source: PeerDirectory.Source, val scope: IChildResourceScope) { var failure: String? = null }
}
