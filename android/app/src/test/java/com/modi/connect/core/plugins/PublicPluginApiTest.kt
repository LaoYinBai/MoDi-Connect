package com.modi.connect.core.plugins

import java.io.File
import java.lang.reflect.Modifier
import org.junit.Assert.*
import org.junit.Test

class PublicPluginApiTest {
    @Test fun `candidate JVM API matches explicit metadata baseline`() {
        val root = generateSequence(File(requireNotNull(System.getProperty("user.dir")))) { it.parentFile }
            .first { File(it, "version.json").isFile }
        val base = File(root, "android/core-contracts/src/main/kotlin/com/modi/connect/core")
        val declaration = Regex("(?m)^(?:@JvmInline\\s+)?(?:(?:data|sealed|value|enum|abstract)\\s+)*(?:class|interface|object)\\s+(\\w+)")
        val topLevel = listOf("plugins", "transports", "channels").flatMap { folder ->
            File(base, folder).walkTopDown().filter { it.extension == "kt" }.flatMap { file ->
                declaration.findAll(file.readText()).map { Class.forName("com.modi.connect.core.$folder.${it.groupValues[1]}") }
            }.toList()
        }
        fun publicClasses(type: Class<*>): List<Class<*>> = listOf(type) +
            type.declaredClasses.filter { Modifier.isPublic(it.modifiers) && !it.isSynthetic }.flatMap(::publicClasses)
        val classes = topLevel.flatMap(::publicClasses).distinctBy { it.name }.sortedBy { it.name }
        assertTrue(classes.size >= 25)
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
