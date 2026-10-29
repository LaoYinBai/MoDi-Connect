package com.modi.connect.transports.p2p.android

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import kotlinx.coroutines.*
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

/** Separate opt-in native probe; does not run in the 63-test portable/plugin suite. */
@RunWith(AndroidJUnit4::class)
class P2pSystemProbeTest {
    @Test fun readOnlyGroupObservationRequiresSystemPermissionAndNeverGrantsOwnership(): Unit = runBlocking {
        val observer = AndroidP2pObserver(InstrumentationRegistry.getInstrumentation().targetContext)
        assertEquals("Manual Android permission/feature gate must be satisfied; do not pm grant or adopt shell identity", P2pObservationAvailability.Available, observer.preflight())
        val observed = withTimeout(5000) { observer.observe() }
        assertFalse(observed.grantsOwnership)
        android.util.Log.i("MoDiP2pProbe", "Native observation completed: state=${observed.state}; ownership=false")
    }
}
