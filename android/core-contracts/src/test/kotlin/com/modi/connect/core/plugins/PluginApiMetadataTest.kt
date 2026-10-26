package com.modi.connect.core.plugins

import java.io.File
import java.util.jar.JarFile
import javax.xml.parsers.DocumentBuilderFactory
import org.junit.Assert.*
import org.junit.Test

class PluginApiMetadataTest {
    @Test fun `SDK identity derives from shared authority and jar metadata not product version`() {
        val source = generateSequence(File(System.getProperty("user.dir"))) { it.parentFile }
            .map { File(it, "plugin-api.props") }.first { it.isFile }
        val factory = DocumentBuilderFactory.newInstance()
        factory.setFeature("http://apache.org/xml/features/disallow-doctype-decl", true)
        val document = factory.newDocumentBuilder().parse(source)
        assertEquals(document.getElementsByTagName("MoDiPluginApiVersion").item(0).textContent, PluginApiMetadata.version)
        assertEquals(document.getElementsByTagName("MoDiPluginAbiEpoch").item(0).textContent.toInt(), PluginApiMetadata.abiEpoch)
        JarFile(System.getProperty("modi.sdk.jar")).use {
            assertEquals(PluginApiMetadata.version, it.manifest.mainAttributes.getValue("MoDi-Plugin-Api-Version"))
        }
    }
}
