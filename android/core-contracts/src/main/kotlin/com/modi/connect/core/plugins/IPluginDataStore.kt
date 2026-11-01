package com.modi.connect.core.plugins

/** Private persistent data shared by one plugin's instances. Flat ASCII names are case-insensitive and stored canonically;
 * never filesystem paths or other owner IDs. */
interface IPluginDataStore {
    suspend fun read(key: String): ByteArray?
    suspend fun write(key: String, value: ByteArray)
    suspend fun delete(key: String)
}
object PluginDataLimits {
    const val maximumValueBytes = 1048576
    const val maximumStoredBytes = 8388608
    const val maximumKeys = 128
}
