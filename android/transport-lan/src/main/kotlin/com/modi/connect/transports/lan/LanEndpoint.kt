package com.modi.connect.transports.lan

import java.net.InetAddress
import java.net.InetSocketAddress

internal object LanEndpoint {
    private val pattern = Regex("\\Audp://([0-9]{1,3}(?:\\.[0-9]{1,3}){3}):([1-9][0-9]{0,4})/?\\z")
    fun parse(value: String): InetSocketAddress {
        require(value.length <= 64)
        val match = pattern.matchEntire(value) ?: throw IllegalArgumentException("Exact udp://IPv4:port required")
        val port = match.groupValues[2].toInt(); require(port in 1..65535)
        val parts = match.groupValues[1].split('.'); val numbers = parts.map { it.toInt() }
        require(numbers.all { it in 0..255 } && parts.zip(numbers).all { (raw, number) -> raw == number.toString() }) { "Noncanonical IPv4 destination" }
        require(numbers[0] in 1..223) { "Unicast destination required" }
        return InetSocketAddress(InetAddress.getByAddress(numbers.map { it.toByte() }.toByteArray()), port)
    }
}
