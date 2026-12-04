package com.modi.connect.core.plugins

import java.io.File
import java.lang.reflect.Modifier
import java.util.jar.JarFile
import org.junit.Assert.*
import org.junit.Test

class PublicPluginApiTest {
    @Test fun `candidate JVM API matches explicit metadata baseline`() {
        val root = generateSequence(File(requireNotNull(System.getProperty("user.dir")))) { it.parentFile }
            .first { File(it, "version.json").isFile }
        val sdkJar = File(root, "android/core-contracts/build/libs/core-contracts.jar")
        val prefixes = listOf("plugins", "transports", "channels", "peers", "sessions", "protocols", "trust").map { "com/modi/connect/core/$it/" }
        // Inspect the built SDK, including generated API. Source regexes miss generated public classes.
        val classes = JarFile(sdkJar).use { jar -> jar.entries().asSequence()
            .filter { it.name.endsWith(".class") && prefixes.any(it.name::startsWith) }
            .map { Class.forName(it.name.removeSuffix(".class").replace('/', '.'), false, IPlugin::class.java.classLoader) }
            .filter { Modifier.isPublic(it.modifiers) && !it.isSynthetic }.toList() }.distinctBy { it.name }.sortedBy { it.name }
        assertTrue(classes.any { it == PluginApiMetadata::class.java })
        assertTrue(classes.size >= 25)
        val loaderPolicy = File(root, "android/plugin-hosting/src/main/java/com/modi/connect/pluginhosting/DexPluginLoader.kt").readText()
        val protectedPrefixes = Regex("\"(com[.]modi[.]connect[.]core[.][a-z]+[.])\"").findAll(loaderPolicy).map { it.groupValues[1] }.toList()
        classes.forEach { type -> assertTrue("Host SDK namespace must reject bundled duplicates: ${type.name}",
            protectedPrefixes.any(type.name::startsWith)) }
        val text = classes.flatMap { type ->
            if (type.isInterface) assertTrue(type.simpleName.startsWith("I"))
            val members = type.declaredMethods.filter { Modifier.isPublic(it.modifiers) && !it.isSynthetic }.map { it.toGenericString() } +
                type.declaredConstructors.filter { Modifier.isPublic(it.modifiers) && !it.isSynthetic }.map { it.toGenericString() } +
                type.declaredFields.filter { Modifier.isPublic(it.modifiers) && !it.isSynthetic }.map { it.toGenericString() }
            members.forEach {
                assertFalse(it.contains("android.content."))
                assertFalse(it.contains("android.app."))
                assertFalse(it.contains("java.net."))
                assertFalse(it.contains("com.modi.connect.ui."))
                assertFalse(it.contains("com.modi.connect.core.connectivity.TransportKind"))
            }
            listOf(type.name) + members.sorted().map { "  $it" }
        }.joinToString("\n", postfix = "\n")
        val baseline = File(root, "scripts/architecture/nextcore2-android-api.txt")
        if (System.getenv("MODI_WRITE_CANDIDATE_API") == "1") baseline.writeText(text)
        assertTrue("Generate and review candidate API baseline explicitly", baseline.isFile)
        assertEquals(baseline.readText().replace("\r\n", "\n"), text)
    }
}
