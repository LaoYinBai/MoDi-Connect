package com.modi.connect.platform.runtime

import android.content.Context
import android.content.ContextWrapper
import com.modi.connect.core.plugins.*
import com.modi.connect.runtime.HostPluginDefinition
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import java.nio.file.Files

class AndroidApplicationCompositionTest {
    @Test fun `shutdown during slow profile open never initializes a late product`() = runBlocking {
        val directory = Files.createTempDirectory("nextcore-app-bootstrap").toFile()
        val context = object : ContextWrapper(null) {
            override fun getApplicationContext(): Context = this
            override fun getFilesDir() = directory
        }
        val entered = CompletableDeferred<Unit>(); val returned = CompletableDeferred<Unit>()
        var starts = 0
        val declaration = PluginManifest(PluginId.parse("test.bootstrap"), "test", "0.1.0", "*", roles = listOf(PluginRole.CoreService))
        val owner = AndroidApplicationComposition(context) { _, _, _ ->
            withContext(NonCancellable) { entered.complete(Unit); returned.await() }
            NextCoreProductComposition.open(directory, listOf(HostPluginDefinition(declaration, { object : IPlugin {
                override suspend fun initialize(context: IPluginContext) { starts++ }
                override suspend fun release() { }
            } })))
        }
        owner.start(); withTimeout(3000) { entered.await() }
        val stopping = async { owner.shutdown() }; delay(50); assertFalse(stopping.isCompleted)
        returned.complete(Unit); withTimeout(3000) { stopping.await() }
        assertEquals(0, starts)
        check(directory.deleteRecursively())
    }
}
