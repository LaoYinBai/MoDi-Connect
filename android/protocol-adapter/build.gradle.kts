import java.security.MessageDigest
import java.util.jar.JarFile

plugins { id("org.jetbrains.kotlin.jvm"); `java-library` }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies {
    api(project(":core-contracts"))
    implementation("com.silvite.modi:modi-protocol-jvm:0.1.1")
    testImplementation(project(":core-runtime"))
    testImplementation("junit:junit:4.13.2")
}
val approvedFile = rootProject.file("../third_party/modi-protocol/protocol-artifacts.v1.json")
val verifyApprovedProtocol = tasks.register("verifyApprovedProtocol") {
    inputs.file(approvedFile)
    doLast {
        exec { commandLine("pwsh", "-NoProfile", "-File", rootProject.file("../scripts/protocol/Verify-ProtocolArtifacts.ps1"),
            "-RepositoryRoot", rootProject.file("..").absolutePath) }
        val manifest = groovy.json.JsonSlurper().parse(approvedFile) as Map<*, *>
        val claim = (manifest["artifacts"] as List<*>).map { it as Map<*, *> }.single { (it["path"] as String).endsWith(".jar") }
        val artifact = configurations.compileClasspath.get().resolvedConfiguration.resolvedArtifacts.single {
            it.moduleVersion.id.group == "com.silvite.modi" && it.moduleVersion.id.name == "modi-protocol-jvm"
        }.file
        val digest = artifact.inputStream().use { input ->
            val hash = MessageDigest.getInstance("SHA-256"); val buffer = ByteArray(8192)
            while (true) { val count = input.read(buffer); if (count < 0) break; hash.update(buffer, 0, count) }
            hash.digest().joinToString("") { "%02x".format(it) }
        }
        check(artifact.length() == (claim["size"] as Number).toLong() && digest == claim["sha256"]) { "Resolved protocol artifact differs from approved bytes" }
    }
}
val integrationRoot = providers.gradleProperty("modiProtocolIntegrationRoot").orNull?.let { file(it) }
val integrationBundle = integrationRoot?.resolve("candidate")
val metadataFile = integrationBundle?.resolve("manifest.json") ?: approvedFile
val lifecycle = integrationRoot?.resolve("lifecycle.json")
val verifyIntegrationCandidate = integrationRoot?.let { root ->
    val hash = providers.gradleProperty("modiProtocolIntegrationManifestSha256").get()
    val verifier = rootProject.file("../scripts/protocol/Verify-IntegrationProtocolCandidate.ps1")
    dependencies.add("compileOnly", files(integrationBundle!!.resolve("modi-protocol-jvm-0.2.0-alpha.1.jar")))
    tasks.register<Exec>("verifyIntegrationProtocolCandidate") {
        commandLine("pwsh", "-NoProfile", "-File", verifier, "-CandidateRoot", root.absolutePath,
            "-ManifestSha256", hash)
    }
}
val generated = layout.buildDirectory.dir("generated/approved-metadata")
val generateApprovedMetadata = tasks.register("generateApprovedMetadata") {
    dependsOn(verifyIntegrationCandidate ?: verifyApprovedProtocol)
    inputs.file(metadataFile)
    lifecycle?.let { inputs.file(it) }
    outputs.dir(generated)
    doLast {
        val manifest = groovy.json.JsonSlurper().parse(metadataFile) as Map<*, *>
        val version = (manifest["artifactVersion"] ?: manifest["protocolVersion"]) as String
        val commit = manifest["sourceCommit"] as String
        val vectors = (if (lifecycle == null) {
            (manifest["vectorSet"] as Map<*, *>)["sha256"]
        } else {
            (manifest["files"] as List<*>).map { it as Map<*, *> }.single { it["file"] == lifecycle.name }["sha256"]
        } as String).lowercase()
        val probe = if (lifecycle == null) """
    fun verifyIntegration(): Boolean = false
    fun integrationIdentityCrypto(): ApprovedProtocolPlugin.IdentityCrypto = error("Integration identity unavailable")
    @Suppress("UNUSED_PARAMETER")
    fun createAdmission(peer: PeerId, authority: IProtocolAdmissionAuthority, issuer: ProtocolInvitationIssuer,
        resources: IResourceScope, now: () -> Long, wallClock: () -> java.time.Instant = java.time.Instant::now,
        transportProviders: () -> List<com.modi.connect.core.transports.TransportProviderDescriptor> = ::emptyList): ProtocolIntegrationAdmission? = null
    @Suppress("UNUSED_PARAMETER")
    fun previewInvitation(presentation: String, now: java.time.Instant): ProtocolInvitationTarget = error("Integration invitation unavailable")
""" else {
            val record = (groovy.json.JsonSlurper().parse(lifecycle) as Map<*, *>)["framingRecordHex"] as String
            check(record.length in 80..8192 && record.length % 2 == 0 && Regex("[0-9a-f]+").matches(record))
            val bytes = record.chunked(2).joinToString(", ") { it.toInt(16).toByte().toString() }
            """fun verifyIntegration(): Boolean {
        val record = byteArrayOf($bytes)
        val hint = try { cn.modiconnect.protocol.ProtocolSession.inspectRecord(record, false) }
        catch (failure: cn.modiconnect.protocol.ProtocolSession.ProtocolException) {
            throw IllegalStateException("Integration native ABI self-check failed", failure)
        }
        check(hint.status == 0 && hint.bytes == record.size.toLong())
        return true
    }
    fun createAdmission(peer: PeerId, authority: IProtocolAdmissionAuthority, issuer: ProtocolInvitationIssuer,
        resources: IResourceScope, now: () -> Long, wallClock: () -> java.time.Instant = java.time.Instant::now,
        transportProviders: () -> List<com.modi.connect.core.transports.TransportProviderDescriptor> = ::emptyList): ProtocolIntegrationAdmission =
        NativeAdmission(peer, authority, issuer, resources, now, wallClock, transportProviders)
    fun integrationIdentityCrypto() = ApprovedProtocolPlugin.IdentityCrypto(
        cn.modiconnect.protocol.HostIdentityCrypto::publicKey,
        cn.modiconnect.protocol.HostIdentityCrypto::initialPeerId,
        cn.modiconnect.protocol.HostIdentityCrypto::sign,
    )
    fun previewInvitation(presentation: String, now: java.time.Instant): ProtocolInvitationTarget {
        val preview = cn.modiconnect.protocol.ProtocolSession.inspectInvitationPresentation(presentation, now.epochSecond, 600)
        val key = preview.identityKey()
        val peer = preview.targetPeer()
        require(preview.identityAlgorithm == 1 && key.size == 32 && preview.mode in 1..2 &&
            cn.modiconnect.protocol.HostIdentityCrypto.initialPeerId(key).contentEquals(peer)) {
            "Invitation target does not match its initial identity"
        }
        val endpoints = preview.hints.map { hint ->
            val endpoint = hint.endpoint().decodeToString(throwOnInvalidSequence = true)
            require(endpoint.none(Char::isISOControl)) { "Invalid invitation endpoint" }
            ProtocolInvitationEndpoint(TransportProviderId.parse(hint.provider().decodeToString(throwOnInvalidSequence = true)),
                TransportEndpoint.parse(endpoint))
        }
        require(endpoints.isNotEmpty() && endpoints.toSet().size == endpoints.size) { "Invitation requires unique endpoints" }
        val mode = if (preview.mode == 2) com.modi.connect.core.protocols.ProtocolAuthorizationMode.Temporary
            else com.modi.connect.core.protocols.ProtocolAuthorizationMode.LongTerm
        return ProtocolInvitationTarget(peer.toProtocolPeerId(), endpoints, java.time.Instant.ofEpochSecond(preview.expiresUnixSeconds), mode)
    }"""
        }
        check(Regex("[0-9A-Za-z.+-]{1,128}").matches(version) && Regex("[0-9a-f]{40}").matches(commit) && Regex("[0-9a-f]{64}").matches(vectors))
        val output = generated.get().file("com/modi/connect/protocoladapter/ApprovedProtocolMetadata.kt").asFile
        output.parentFile.mkdirs()
        output.writeText("""package com.modi.connect.protocoladapter

import com.modi.connect.core.connectivity.PeerId
import com.modi.connect.core.connectivity.TransportEndpoint
import com.modi.connect.core.plugins.IResourceScope
import com.modi.connect.core.plugins.TransportProviderId
import com.modi.connect.core.protocols.ProtocolInvitationEndpoint
import com.modi.connect.core.protocols.ProtocolInvitationTarget

internal object ApprovedProtocolMetadata {
    const val version = "$version"
    const val commit = "$commit"
    const val vectors = "$vectors"
    $probe
}
""")
    }
}
kotlin.sourceSets.main {
    kotlin.srcDir(generated)
    if (integrationRoot != null) kotlin.srcDir("src/integration/kotlin")
}
tasks.named("compileKotlin") { dependsOn(generateApprovedMetadata) }

// Private local consumer verification. These dependencies never enter an APK or a main source set.
providers.gradleProperty("modiProtocolCandidateRoot").orNull?.let { path ->
    val candidate = file(path)
    val vector = candidate.resolve("lifecycle.json")
    val pakeVector = rootProject.file("../scripts/architecture/nextcore2-pake-verifier-vector.json")
    val jvm = candidate.resolve("jvm")
    val jar = jvm.resolve("modi-protocol-jvm-0.2.0-alpha.1.jar")
    val native = listOf(jvm.resolve("modi_protocol.dll"), jvm.resolve("modi_protocol_jni.dll"))
    val manifest = candidate.resolve("candidate/manifest.json")
    val checkCandidate = tasks.register("verifyLocalProtocolCandidate") {
        inputs.files(vector, jar, manifest, native)
        doLast {
            val metadata = groovy.json.JsonSlurper().parse(manifest) as Map<*, *>
            check(metadata["apiVersion"] == 1 && metadata["abiVersion"] == 1 &&
                metadata["sourceTreeDirty"] == false && metadata["releaseApproved"] == false && metadata["wireAvailable"] == false)
            val entries = (metadata["files"] as List<*>).map { it as Map<*, *> }
            (listOf(vector, jar) + native).forEach { file ->
                val expected = entries.single { it["file"] == file.name }
                val digest = MessageDigest.getInstance("SHA-256").digest(file.readBytes()).joinToString("") { "%02x".format(it) }
                check(file.length() == (expected["bytes"] as Number).toLong() &&
                    digest.equals(expected["sha256"] as String, ignoreCase = true)) { "Candidate identity mismatch: ${file.name}" }
            }
            JarFile(jar).use { archive ->
                val attributes = checkNotNull(archive.manifest) { "Missing candidate JVM package identity" }.mainAttributes
                val vectorHash = entries.single { it["file"] == vector.name }["sha256"]
                check(attributes.getValue("Implementation-Version") == metadata["artifactVersion"] &&
                    attributes.getValue("MoDi-Protocol-Commit") == metadata["sourceCommit"] &&
                    attributes.getValue("MoDi-Protocol-Source-Tree") == "clean" &&
                    attributes.getValue("MoDi-Protocol-Vector-SHA256") == vectorHash) {
                    "Candidate JVM package identity differs from the manifest"
                }
            }
        }
    }
    dependencies.add("testImplementation", files(jar))
    dependencies.add("testImplementation", project(":core-peers"))
    dependencies.add("testImplementation", project(":core-sessions"))
    dependencies.add("testImplementation", project(":core-state"))
    dependencies.add("testImplementation", project(":audio-plugin"))
    dependencies.add("testImplementation", files(rootProject.file("app/libs/concentus-1.0.1.jar")))
    kotlin.sourceSets.test {
        kotlin.srcDir("src/candidateTest/kotlin")
        kotlin.srcDir(rootProject.file("app/src/main/java/com/modi/connect/platform/admission"))
        kotlin.srcDir(rootProject.file("../examples/plugins/android/src/main/kotlin"))
    }
    tasks.named<Test>("test") {
        dependsOn(checkCandidate)
        inputs.files(vector, jar, native, manifest, pakeVector)
        systemProperty("java.library.path", jvm.absolutePath)
        doFirst {
            val vectors = groovy.json.JsonSlurper().parse(vector) as Map<*, *>
            listOf("framingRecordHex", "createHex", "stopHex", "dynamicInvitationHex", "identityPublicHex",
                "identityInitialPeerHex").forEach {
                systemProperty("modi.protocol.candidate.$it", vectors[it] as String)
            }
            val pake = groovy.json.JsonSlurper().parse(pakeVector) as Map<*, *>
            check(pake["schemaVersion"] == 1 && pake["synthetic"] == true)
            listOf("parametersHex", "verifierHex", "passwordHex").forEach {
                systemProperty("modi.protocol.candidate.$it", pake[it] as String)
            }
        }
    }
    tasks.named("compileTestKotlin") { dependsOn(checkCandidate) }
}
