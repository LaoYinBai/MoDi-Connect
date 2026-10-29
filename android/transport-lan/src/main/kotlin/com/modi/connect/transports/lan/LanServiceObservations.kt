package com.modi.connect.transports.lan

import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.transports.*
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import java.time.Duration
import java.time.Instant
import java.util.Collections

/** LAN-local DNS-SD reachability metadata; never opens a connection or changes trusted peer state. */
class LanServiceObservations(private val clock: () -> Instant = { Instant.now() }, private val maximumServices: Int = 256) : ITransportDiscovery {
    private val gate = Any()
    private var current: Epoch? = null
    init { require(maximumServices in 1..1024) }
    fun openEpoch(): Epoch = synchronized(gate) {
        check(current == null || current!!.closed) { "Previous discovery epoch still active" }
        Epoch().also { current = it }
    }
    override suspend fun discover(): List<TransportObservation> {
        currentCoroutineContext().ensureActive()
        return synchronized(gate) {
            val epoch = current ?: return@synchronized emptyList()
            if (epoch.closed) return@synchronized emptyList()
            epoch.slots.entries.removeIf {
                if (it.value.observation == null || it.value.expires > clock()) false
                else { it.value.observation = null; it.value.completed }
            }
            Collections.unmodifiableList(epoch.slots.values.mapNotNull { it.observation })
        }
    }
    inner class Epoch internal constructor() {
        internal var closed = false
        internal val slots = mutableMapOf<String, Lookup>()
        fun beginLookup(serviceKey: String): Lookup {
            require(serviceKey.isNotBlank() && serviceKey.length <= 512 && serviceKey.none(Char::isISOControl))
            return synchronized(gate) {
                check(!closed && current === this) { "Discovery epoch stopped" }
                check(serviceKey in slots || slots.size < maximumServices) { "Service observation budget exceeded" }
                val previous = slots[serviceKey]
                Lookup(serviceKey).also { it.observation = previous?.observation; it.expires = previous?.expires ?: Instant.EPOCH; slots[serviceKey] = it }
            }
        }
        fun lost(serviceKey: String): Unit = synchronized(gate) { if (!closed && current === this) slots.remove(serviceKey); Unit }
        fun close(): Unit = synchronized(gate) { if (!closed) { closed = true; slots.clear(); if (current === this) current = null } }
        inner class Lookup internal constructor(private val key: String) {
            internal var completed = false
            internal var observation: TransportObservation? = null
            internal var expires = Instant.EPOCH
            fun resolve(endpoint: TransportEndpoint, displayName: String?, timeToLive: Duration): Boolean = synchronized(gate) {
                if (completed || closed || current !== this@Epoch || slots[key] !== this) return@synchronized false
                LanEndpoint.parse(endpoint.value)
                require(displayName == null || displayName.length <= 128 && displayName.none(Char::isISOControl))
                require(!timeToLive.isNegative && !timeToLive.isZero && timeToLive <= Duration.ofMinutes(10))
                observation = TransportObservation(endpoint, displayName); expires = clock().plus(timeToLive); completed = true; true
            }
            fun cancel(): Unit = synchronized(gate) { completed = true; if (observation == null && slots[key] === this) slots.remove(key); Unit }
        }
    }
}
