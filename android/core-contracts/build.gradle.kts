plugins {
    id("org.jetbrains.kotlin.jvm")
    `java-library`
    `maven-publish`
}

val sdkAuthority = rootProject.file("../plugin-api.props")
val sdkXmlFactory = javax.xml.parsers.DocumentBuilderFactory.newInstance().apply {
    setFeature("http://apache.org/xml/features/disallow-doctype-decl", true)
    setFeature("http://xml.org/sax/features/external-general-entities", false)
    setFeature("http://xml.org/sax/features/external-parameter-entities", false)
}
val sdkDocument = sdkXmlFactory.newDocumentBuilder().parse(sdkAuthority)
val sdkApiVersion = sdkDocument.getElementsByTagName("MoDiPluginApiVersion").item(0).textContent.trim()
val sdkAbiEpoch = sdkDocument.getElementsByTagName("MoDiPluginAbiEpoch").item(0).textContent.trim().toInt()
require(Regex("[0-9]+\\.[0-9]+\\.[0-9]+(?:-[A-Za-z0-9.-]+)?(?:\\+[A-Za-z0-9.-]+)?").matches(sdkApiVersion) && sdkAbiEpoch in 1..65534)
group = "com.modi.connect"
version = sdkApiVersion
val sdkGenerated = layout.buildDirectory.dir("generated/sdk-metadata")
val generateSdkMetadata = tasks.register("generateSdkMetadata") {
    inputs.file(sdkAuthority)
    outputs.dir(sdkGenerated)
    doLast {
        val output = sdkGenerated.get().file("com/modi/connect/core/plugins/PluginApiMetadata.kt").asFile
        output.parentFile.mkdirs()
        output.writeText("""
            package com.modi.connect.core.plugins
            /** Generated from plugin-api.props. Independent of App Version/Build. */
            object PluginApiMetadata {
                const val version: String = "$sdkApiVersion"
                const val abiEpoch: Int = $sdkAbiEpoch
            }
        """.trimIndent())
    }
}

java {
    sourceCompatibility = JavaVersion.VERSION_17
    targetCompatibility = JavaVersion.VERSION_17
    withSourcesJar()
}
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
kotlin.sourceSets.getByName("main").kotlin.srcDir(sdkGenerated)
tasks.named("compileKotlin") { dependsOn(generateSdkMetadata) }
tasks.named("sourcesJar") { dependsOn(generateSdkMetadata) }
tasks.jar {
    archiveFileName.set("core-contracts.jar") // Internal task path stays stable; publication uses the SDK identity.
    manifest.attributes("Implementation-Version" to sdkApiVersion, "MoDi-Plugin-Api-Version" to sdkApiVersion, "MoDi-Plugin-Abi-Epoch" to sdkAbiEpoch)
    from(rootProject.file("../LICENSE")) { into("META-INF") }
}
tasks.named<Jar>("sourcesJar") { from(rootProject.file("../LICENSE")) { into("META-INF") } }
tasks.test {
    dependsOn(tasks.jar)
    inputs.file(sdkAuthority)
    systemProperty("modi.sdk.jar", tasks.jar.get().archiveFile.get().asFile.absolutePath)
}
publishing {
    publications {
        create<MavenPublication>("pluginSdk") {
            from(components["java"]); artifactId = "modi-plugin-sdk"
            pom {
                name.set("MoDi experimental plugin SDK")
                description.set("Local candidate contracts; no stable SDK or malicious-code sandbox guarantee.")
                url.set("https://github.com/LaoYinBai/MoDi-Connect")
                licenses { license { name.set("Repository LICENSE (GNU GPL v3)"); url.set("https://github.com/LaoYinBai/MoDi-Connect/blob/main/LICENSE") } }
            }
        }
    }
    repositories { maven { name = "candidate"; url = layout.buildDirectory.dir("candidate-repository").get().asFile.toURI() } }
}

dependencies {
    api("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.9.0")
    testImplementation("junit:junit:4.13.2")
}

tasks.test {
    inputs.file(rootProject.file("../scripts/architecture/nextcore2-channel-sequence-vectors.tsv"))
}
