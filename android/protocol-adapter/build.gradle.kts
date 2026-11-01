import java.security.MessageDigest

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
