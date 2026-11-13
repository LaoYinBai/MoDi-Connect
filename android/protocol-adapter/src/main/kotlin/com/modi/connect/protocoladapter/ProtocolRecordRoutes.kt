package com.modi.connect.protocoladapter

/** One physical connection owns these routing hints. Native still authenticates each record. */
internal class ProtocolRecordRoutes<T : Any>(private val capacity: Int) {
    internal data class Context(val first: Long, val second: Long) {
        companion object {
            fun parse(alias: ByteArray): Context {
                require(alias.size == 16) { "Expected a 16-byte context" }
                fun word(start: Int): Long {
                    var value = 0L
                    for (i in 0..7) value = value or ((alias[start + i].toLong() and 255) shl (i * 8))
                    return value
                }
                return Context(word(0), word(8)).also {
                    require(it.first != 0L || it.second != 0L) { "Empty context" }
                }
            }
        }
    }

    internal class Route<T : Any>(val context: Context, val owner: T)
    private val routes = mutableMapOf<Context, Route<T>>()
    init { require(capacity > 0) }

    fun register(alias: ByteArray, owner: T): Route<T> = synchronized(routes) {
        val key = Context.parse(alias)
        check(routes.size < capacity && key !in routes) { "Protocol route unavailable" }
        Route(key, owner).also { routes[key] = it }
    }

    fun find(alias: ByteArray): T? = synchronized(routes) { routes[Context.parse(alias)]?.owner }

    fun remove(route: Route<T>): Boolean = synchronized(routes) {
        routes[route.context] === route && routes.remove(route.context) != null
    }
}
