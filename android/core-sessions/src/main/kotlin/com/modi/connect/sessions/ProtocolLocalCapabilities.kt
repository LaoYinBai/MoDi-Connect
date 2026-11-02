package com.modi.connect.sessions

import com.modi.connect.core.plugins.*
import com.modi.connect.core.protocols.*
import kotlinx.coroutines.*

internal class ProtocolLocalCapabilityPublication(private val profile: IProtocolLocalCapabilities,
    private val binding: ProtocolSessionBinding, private val current: () -> Boolean,
    private val failed: (Throwable) -> Unit) {
    private val lifetime = Job()
    private var work: IOwnedWork? = null
    suspend fun start(read: () -> List<ProvidedService>, resources: IResourceScope) {
        var published = capture(read)
        profile.updateLocalCapabilities(published); currentCoroutineContext().ensureActive()
        check(current() && profile.binding == binding) { "Session ended during capability publication" }
        work = resources.launch {
            coroutineScope {
                val handle = lifetime.invokeOnCompletion { cancel(CancellationException("Session ended")) }
                try {
                    while (isActive) {
                        delay(1000)
                        check(current() && profile.binding == binding) { "Capability authority revoked" }
                        val next = capture(read)
                        if (published != next) { profile.updateLocalCapabilities(next); published = next }
                    }
                } catch (cancelled: CancellationException) { if (isActive) failed(cancelled) }
                catch (error: Throwable) { failed(error) }
                finally { handle.dispose() }
            }
        }
    }
    suspend fun close() {
        lifetime.cancel(); work?.requestCancel()
        try { work?.awaitCompletion() } catch (_: CancellationException) { }
    }
    private fun capture(read: () -> List<ProvidedService>): List<ProvidedService> {
        val items = read().take(513)
        require(items.size <= 512 && items.map { it.capabilityId }.distinct().size == items.size &&
            items.all { CapabilityId.tryParse(it.capabilityId.value) != null && it.contractVersion.isNotBlank() }) { "Invalid local capability publication" }
        return items.sortedBy { it.capabilityId.value }
    }
}
