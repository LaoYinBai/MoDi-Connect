package com.modi.connect.core.plugins

import java.io.File
import org.junit.Assert.*
import org.junit.Test

class SharedPluginVectorTest {
    @Test fun `candidate contracts match cross platform vectors`() {
        val vectors = generateSequence(File(requireNotNull(System.getProperty("user.dir")))) { it.parentFile }
            .map { File(it, "scripts/architecture/nextcore2-plugin-vectors.tsv") }
            .first { it.isFile }.readLines().filter { it.isNotEmpty() && !it.startsWith("#") }
        assertTrue(vectors.size >= 18)
        for (line in vectors) {
            val fields = line.split('\t')
            assertEquals(4, fields.size)
            when (fields[0]) {
                "identity", "identityEscaped" -> {
                    val value = fields[1].replace("\\n", "\n").replace("\\r", "\r").replace("\\t", "\t")
                    assertEquals(fields[3] == "valid", PluginId.tryParse(value) != null)
                    assertEquals(fields[3] == "valid", TransportProviderId.tryParse(value) != null)
                    assertEquals(fields[3] == "valid", CapabilityId.tryParse(value) != null)
                }
                "generation" -> {
                    if (fields[3] == "valid") assertEquals(fields[1].toLong(), ExecutionGeneration.from(fields[1].toLong()).value)
                    else assertThrows(IllegalArgumentException::class.java) { ExecutionGeneration.from(fields[1].toLong()) }
                }
                "deployment" -> {
                    val remote = if (fields[2] == "None") emptyList() else listOf(RemoteCapabilityRequirement(
                        CapabilityId.parse("community.echo"), "*",
                        if (fields[2] == "Companion") PluginId.parse("community.companion") else null))
                    val manifest = PluginManifest(PluginId.parse("community.echo"), "community.author", "0.1.0", "*",
                        deployment = PluginDeployment.valueOf(fields[1]), roles = listOf(PluginRole.Business), remoteRequirements = remote)
                    assertEquals(if (fields[3] == "valid") emptySet<ManifestIssue>() else setOf(ManifestIssue.valueOf(fields[3])),
                        PluginManifestValidator.checkShape(manifest))
                }
                else -> error("Unknown shared vector category")
            }
        }
    }
}
