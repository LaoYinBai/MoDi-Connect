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
val generated = layout.buildDirectory.dir("generated/approved-metadata")
val generateApprovedMetadata = tasks.register("generateApprovedMetadata") {
    dependsOn(verifyApprovedProtocol); inputs.file(approvedFile); outputs.dir(generated)
    doLast {
        val manifest = groovy.json.JsonSlurper().parse(approvedFile) as Map<*, *>
        val version = manifest["protocolVersion"] as String; val commit = manifest["sourceCommit"] as String
        val vectors = (manifest["vectorSet"] as Map<*, *>)["sha256"] as String
        check(Regex("[0-9A-Za-z.+-]{1,128}").matches(version) && Regex("[0-9a-f]{40}").matches(commit) && Regex("[0-9a-f]{64}").matches(vectors))
        val output = generated.get().file("com/modi/connect/protocoladapter/ApprovedProtocolMetadata.kt").asFile
        output.parentFile.mkdirs()
        output.writeText("""package com.modi.connect.protocoladapter
internal object ApprovedProtocolMetadata {
    const val version = "$version"
    const val commit = "$commit"
    const val vectors = "$vectors"
}
""")
    }
}
kotlin.sourceSets.main { kotlin.srcDir(generated) }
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
    dependencies.add("testImplementation", project(":core-sessions"))
    dependencies.add("testImplementation", project(":core-state"))
    kotlin.sourceSets.test { kotlin.srcDir("src/candidateTest/kotlin") }
    tasks.named<Test>("test") {
        dependsOn(checkCandidate)
        inputs.files(vector, jar, native, manifest, pakeVector)
        systemProperty("java.library.path", jvm.absolutePath)
        doFirst {
            val vectors = groovy.json.JsonSlurper().parse(vector) as Map<*, *>
            listOf("framingRecordHex", "createHex", "stopHex").forEach {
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
