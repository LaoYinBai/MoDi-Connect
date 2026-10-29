package com.modi.connect.state

import com.google.gson.*
import com.google.gson.stream.JsonReader
import com.google.gson.stream.JsonToken
import java.io.*
import java.nio.ByteBuffer
import java.util.UUID

/** Explicit field codec: no reflection DTO deserialization, unknown/defaulted trust fields or duplicate keys. */
internal object NextCoreStateCodec {
    private val gson = GsonBuilder().serializeNulls().disableHtmlEscaping().create()
    fun encode(state: NextCoreStateSnapshot): ByteArray {
        val root = JsonObject().apply {
            addProperty("schemaVersion", state.schemaVersion); addProperty("revision", state.revision); addProperty("localPeer", state.localPeer)
            add("peers", JsonArray().also { array -> state.peers.forEach { peer -> array.add(JsonObject().apply {
                addProperty("id", peer.id); addProperty("alias", peer.alias); addProperty("policy", peer.policy.name)
            }) } })
            add("recoveries", JsonArray().also { array -> state.recoveries.forEach { item -> array.add(JsonObject().apply {
                addProperty("scope", item.scope); addProperty("peer", item.peer); addProperty("provider", item.provider); addProperty("cycle", item.cycle.toString())
                addProperty("attempts", item.attempts); addProperty("phase", item.phase.name); addProperty("notificationClaimed", item.notificationClaimed)
            }) } })
        }
        return gson.toJson(root).toByteArray(Charsets.UTF_8)
    }
    fun read(file: File): NextCoreStateSnapshot {
        val output = ByteArrayOutputStream()
        file.inputStream().use { input ->
            val buffer = ByteArray(8192)
            while (true) { val count = input.read(buffer); if (count < 0) break; require(output.size() + count <= 262144); output.write(buffer, 0, count) }
        }
        val text = Charsets.UTF_8.newDecoder().decode(ByteBuffer.wrap(output.toByteArray())).toString()
        val root = JsonReader(StringReader(text)).use { reader ->
            reader.strictness = Strictness.STRICT
            val value = readValue(reader, 0); require(reader.peek() == JsonToken.END_DOCUMENT); value.asJsonObject
        }
        root.keys("schemaVersion", "revision", "localPeer", "peers", "recoveries")
        val peers = root.getAsJsonArray("peers").map { value -> value.asJsonObject.let { peer ->
            peer.keys("id", "alias", "policy")
            StoredPeer(peer.string("id"), if (peer["alias"].isJsonNull) null else peer.string("alias"), RememberedPeerPolicy.valueOf(peer.string("policy")))
        } }
        val recoveries = root.getAsJsonArray("recoveries").map { value -> value.asJsonObject.let { item ->
            item.keys("scope", "peer", "provider", "cycle", "attempts", "phase", "notificationClaimed")
            require(item["notificationClaimed"].asJsonPrimitive.isBoolean)
            StoredRecovery(item.string("scope"), item.string("peer"), item.string("provider"), UUID.fromString(item.string("cycle")),
                item.number("attempts").toInt(), RecoveryPhase.valueOf(item.string("phase")), item["notificationClaimed"].asBoolean)
        } }
        return NextCoreStateSnapshot(root.number("schemaVersion").toInt(), root.number("revision").toLong(), root.string("localPeer"), peers, recoveries).also(::validate)
    }
    private fun JsonObject.keys(vararg names: String) { require(keySet() == names.toSet()) { "Missing or unknown state fields" } }
    private fun JsonObject.string(name: String): String { val value = getAsJsonPrimitive(name); require(value.isString); return value.asString }
    private fun JsonObject.number(name: String): String { val value = getAsJsonPrimitive(name); require(value.isNumber); return value.asString }
    private fun readValue(reader: JsonReader, depth: Int): JsonElement {
        require(depth <= 8)
        return when (reader.peek()) {
            JsonToken.BEGIN_OBJECT -> JsonObject().also { result ->
                reader.beginObject(); while (reader.hasNext()) { val name = reader.nextName(); require(!result.has(name)) { "Duplicate state property" }; result.add(name, readValue(reader, depth + 1)) }; reader.endObject()
            }
            JsonToken.BEGIN_ARRAY -> JsonArray().also { reader.beginArray(); while (reader.hasNext()) it.add(readValue(reader, depth + 1)); reader.endArray() }
            JsonToken.STRING -> JsonPrimitive(reader.nextString())
            JsonToken.NUMBER -> {
                val number = reader.nextString(); require(Regex("-?(0|[1-9][0-9]*)").matches(number)) { "Only integer state fields are admitted" }
                JsonPrimitive(java.math.BigInteger(number))
            }
            JsonToken.BOOLEAN -> JsonPrimitive(reader.nextBoolean())
            JsonToken.NULL -> { reader.nextNull(); JsonNull.INSTANCE }
            else -> error("Invalid JSON state token")
        }
    }
}
