package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.IPluginDataStore
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.io.File
import java.nio.file.Files

class PluginDataStoreTest {
    @Test fun `private owner values persist and read buffers are detached`() = owned { root ->
        val first: IPluginDataStore = FilePluginDataStore(File(root, "first"))
        val second: IPluginDataStore = FilePluginDataStore(File(root, "second"))
        val bytes = byteArrayOf(1, 2, 3); first.write("SETTINGS.JSON", bytes); bytes[0] = 9
        val read = first.read("settings.json")!!; assertEquals(1, read[0].toInt()); read[0] = 8
        assertEquals(1, first.read("settings.json")!![0].toInt()); assertNull(second.read("settings.json"))
        val reopened: IPluginDataStore = FilePluginDataStore(File(root, "first"))
        assertArrayEquals(byteArrayOf(1, 2, 3), reopened.read("settings.json"))
        second.delete("settings.json"); assertNotNull(reopened.read("settings.json"))
    }
    @Test fun `invalid keys cannot create files and quotas are private to each owner`() = owned { root ->
        val store: IPluginDataStore = FilePluginDataStore(File(root, "data"))
        for (key in listOf("../escape", "sub/key", "C:\\escape", ".pending-" + "0".repeat(32), "CON.txt", "trailing."))
            assertTrue(runCatching { store.write(key, byteArrayOf(1)) }.exceptionOrNull() is IllegalArgumentException)
        assertTrue(root.listFiles().orEmpty().isEmpty())
        store.write("state", byteArrayOf(42))
        assertTrue(runCatching { store.write("state", ByteArray(1048577)) }.isFailure)
        assertArrayEquals(byteArrayOf(42), store.read("state")); store.delete("state")
        repeat(8) { store.write("large$it", ByteArray(1048576)) }
        assertTrue(runCatching { store.write("extra", ByteArray(1048576)) }.isFailure)
        val other: IPluginDataStore = FilePluginDataStore(File(root, "other"))
        other.write("extra", byteArrayOf(7)); assertArrayEquals(byteArrayOf(7), other.read("extra"))
    }
    private fun owned(body: suspend (File) -> Unit) = runBlocking {
        val root = Files.createTempDirectory("modi-plugin-data-test-").toFile()
        try { body(root) }
        finally {
            check(root.canonicalFile.parentFile == File(requireNotNull(System.getProperty("java.io.tmpdir"))).canonicalFile)
            check(root.name.startsWith("modi-plugin-data-test-")); root.deleteRecursively()
        }
    }
}
