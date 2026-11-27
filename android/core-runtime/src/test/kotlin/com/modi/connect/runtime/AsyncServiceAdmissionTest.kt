package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.*
import kotlinx.coroutines.flow.Flow
import org.junit.Assert.*
import org.junit.Test

interface IDeferredResultService { suspend fun read(): Deferred<Int> }
interface INestedFlowService { suspend fun read(): Flow<Int> }
interface ICustomCounterFlow : Flow<Int>
interface ICustomFlowService { fun read(): ICustomCounterFlow }
interface IByteArrayFlowService { fun read(): Flow<ByteArray> }
interface ILeakedScopeService { suspend fun read(): IResourceScope }
interface INativeControlProfile : IHostControl { suspend fun inspect(): Int }

class AsyncServiceAdmissionTest {
    @Test fun `management control is not a general plugin service`() = reject(IPluginImportCommands::class.java)
    @Test fun `catalog control is not a general plugin service`() = reject(IPluginManagementCommands::class.java)
    @Test fun `generic native profile marker prevents privilege publication`() = reject(INativeControlProfile::class.java)
    @Test fun `unmanaged nested job is rejected`() = reject(IDeferredResultService::class.java)
    @Test fun `unwrapped flow returned from suspend is rejected`() = reject(INestedFlowService::class.java)
    @Test fun `unwrapped flow subtype is rejected`() = reject(ICustomFlowService::class.java)
    @Test fun `top level byte array flow is accepted`() = runBlocking {
        val scope = OwnedResourceScope(); val registry = ScopedServiceRegistry(); val cap = CapabilityId.parse("test.byte-flow")
        val manifest = PluginManifest(PluginId.parse("test.byte-flow-provider"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(cap, "0.1.0")))
        registry.bindPublisher(manifest, PluginInstanceId.new(), scope).publish(cap, IByteArrayFlowService::class.java) {
            object : IByteArrayFlowService { override fun read() = kotlinx.coroutines.flow.emptyFlow<ByteArray>() }
        }
        scope.stop()
    }
    @Test fun `scope authority cannot escape in suspended result`() = reject(ILeakedScopeService::class.java)
    private fun <T : Any> reject(contract: Class<T>) = runBlocking {
        val scope = OwnedResourceScope(); val registry = ScopedServiceRegistry(); val cap = CapabilityId.parse("test.admission")
        val manifest = PluginManifest(PluginId.parse("test.admission-provider"), "test.publisher", "0.1.0", "*",
            roles = listOf(PluginRole.CoreService), providedServices = listOf(ProvidedService(cap, "0.1.0")))
        val failure = runCatching { registry.bindPublisher(manifest, PluginInstanceId.new(), scope).publish(cap, contract) { error("must not be created") } }.exceptionOrNull()
        assertTrue("Actual admission result: $failure", failure is ServiceAccessException)
        scope.stop()
    }
}
