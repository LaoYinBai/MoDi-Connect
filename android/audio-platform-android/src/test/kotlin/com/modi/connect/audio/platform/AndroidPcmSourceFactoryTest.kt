package com.modi.connect.audio.platform

import kotlinx.coroutines.runBlocking
import org.junit.Test

class AndroidPcmSourceFactoryTest {
    @Test fun `factory and unused usage release do not require Android audio APIs or a permission prompt`() = runBlocking {
        // Local JVM deliberately has throwing Android stubs. Any premature native acquisition fails.
        val lease = AndroidPcmSourceFactory.microphone()
        lease.release(); lease.release()
    }
}
