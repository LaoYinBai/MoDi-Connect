package com.modi.connect.ui

import com.modi.connect.ui.contracts.IClientUiBackend
import org.junit.Assert.*
import org.junit.Test

class UiClientContractTest {
    @Test fun `existing backend is an actual consumer of the public UI contract`() {
        assertTrue(IClientUiBackend::class.java.isAssignableFrom(com.modi.connect.platform.runtime.NextCoreAndroidClient::class.java))
    }
    @Test fun `client UI backend grants commands and snapshots but not host lifecycle`() {
        val methods = IClientUiBackend::class.java.methods.map { it.name }
        assertTrue("getAudioStates" in methods)
        assertTrue("selectLink" in methods && "currentStartRequest" in methods)
        assertFalse(methods.any { it in setOf("start", "close", "shutdown", "dispose", "getLinkManager") })
        assertFalse(IClientUiBackend::class.java.methods.any { method ->
            (method.parameterTypes.toList() + method.returnType).any { it.name.startsWith("com.modi.protocol") || it.name.contains("MoDiRuntime") }
        })
    }
}
