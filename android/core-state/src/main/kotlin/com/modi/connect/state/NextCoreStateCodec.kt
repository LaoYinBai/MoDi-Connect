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
            state.admissions?.let { admissions ->
                add("admissions", JsonArray().also { array ->
                    admissions.forEach { item ->
                        array.add(JsonObject().apply {
                            addProperty("instance", item.instance)
                            addProperty("logicalSession", item.logicalSession)
                            addProperty("localPeer", item.localPeer)
                            addProperty("remotePeer", item.remotePeer)
                            addProperty("identityAlgorithm", item.identityAlgorithm)
                            addProperty("publicKey", item.publicKey)
                            addProperty("bindingDigest", item.bindingDigest)
                            addProperty("mechanismDigest", item.mechanismDigest)
                            addProperty("authorization", item.authorization)
                            addProperty("grantRevision", item.grantRevision)
                            addProperty("grantDeadline", item.grantDeadline)
                            addProperty("permissionDigest", item.permissionDigest)
                            addProperty("confirmed", item.confirmed)
                            item.issuerPeer?.let { addProperty("issuerPeer", it) }
                            item.recoveryRevision?.let { addProperty("recoveryRevision", it) }
                        })
                    }
                })
            }
            state.trustDomain?.let { domain ->
                add("trustDomain", JsonObject().apply {
                    addProperty("id", domain.id)
                    addProperty("authorityPeer", domain.authorityPeer)
                    addProperty("publicKey", domain.publicKey)
                    addProperty("rootRevision", domain.rootRevision)
                })
            }
            state.pendingTrustImport?.let { pending ->
                add("pendingTrustImport", JsonObject().apply {
                    addProperty("backupDigest", pending.backupDigest)
                    addProperty("sourcePeer", pending.sourcePeer)
                    addProperty("sourceRevision", pending.sourceRevision)
                    add("pendingPeers", JsonArray().also { array -> pending.pendingPeers.forEach { array.add(it) } })
                })
            }
            state.recoveryAuthority?.let { recovery ->
                add("recoveryAuthority", JsonObject().apply {
                    addProperty("revision", recovery.revision)
                    addProperty("publicKey", recovery.publicKey)
                    addProperty("rootSignature", recovery.rootSignature)
                })
            }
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
        val schema = root.number("schemaVersion").toInt()
        val common = arrayOf("schemaVersion", "revision", "localPeer", "peers", "recoveries")
        when (schema) {
            1 -> root.keys(*common)
            2 -> root.keys(*common, "admissions")
            3 -> root.keys(*common, "admissions", "trustDomain")
            4 -> root.keys(*common, "admissions", "trustDomain", "pendingTrustImport")
            5 -> root.keys(*common, "admissions", "trustDomain", "recoveryAuthority",
                *(if (root.has("pendingTrustImport")) arrayOf("pendingTrustImport") else emptyArray()))
            else -> error("Unknown state schema")
        }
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
        val admissions = root.getAsJsonArray("admissions")?.map { value ->
            val item = value.asJsonObject
            val optional = listOf("issuerPeer", "recoveryRevision").filter(item::has).toTypedArray()
            item.keys("instance", "logicalSession", "localPeer", "remotePeer", "identityAlgorithm", "publicKey",
                "bindingDigest", "mechanismDigest", "authorization", "grantRevision", "grantDeadline", "permissionDigest", "confirmed", *optional)
            require(item["confirmed"].asJsonPrimitive.isBoolean)
            StoredAdmission(item.string("instance"), item.string("logicalSession"), item.string("localPeer"),
                item.string("remotePeer"), item.number("identityAlgorithm").toInt(), item.string("publicKey"),
                item.string("bindingDigest"), item.string("mechanismDigest"), item.string("authorization"),
                item.number("grantRevision").toLong(), item.string("grantDeadline"), item.string("permissionDigest"),
                item["confirmed"].asBoolean, if (item.has("issuerPeer")) item.string("issuerPeer") else null,
                if (item.has("recoveryRevision")) item.number("recoveryRevision").toLong() else null)
        }
        val domain = root.getAsJsonObject("trustDomain")?.let { item ->
            item.keys("id", "authorityPeer", "publicKey", "rootRevision")
            StoredTrustDomain(item.string("id"), item.string("authorityPeer"), item.string("publicKey"),
                item.number("rootRevision").toLong())
        }
        val pending = root.getAsJsonObject("pendingTrustImport")?.let { item ->
            item.keys("backupDigest", "sourcePeer", "sourceRevision", "pendingPeers")
            val pendingPeers = item.getAsJsonArray("pendingPeers").map { peer ->
                require(peer.asJsonPrimitive.isString)
                peer.asString
            }
            PendingTrustConfigurationImport(item.string("backupDigest"), item.string("sourcePeer"),
                item.number("sourceRevision").toLong(), pendingPeers)
        }
        val recovery = root.getAsJsonObject("recoveryAuthority")?.let { item ->
            item.keys("revision", "publicKey", "rootSignature")
            StoredRecoveryAuthority(item.number("revision").toLong(),
                if (item["publicKey"].isJsonNull) null else item.string("publicKey"), item.string("rootSignature"))
        }
        return NextCoreStateSnapshot(schema, root.number("revision").toLong(), root.string("localPeer"), peers, recoveries,
            admissions, domain, pending, recovery).also(::validate)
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
