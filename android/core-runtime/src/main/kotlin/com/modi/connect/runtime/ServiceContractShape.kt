package com.modi.connect.runtime

import com.modi.connect.core.plugins.*
import kotlinx.coroutines.Job
import kotlinx.coroutines.flow.Flow
import java.lang.reflect.*
import java.util.concurrent.CompletionStage
import java.util.concurrent.Future
import kotlin.coroutines.Continuation

/** Only shapes actually guarded by the SDK are admitted. This is not arbitrary-code isolation. */
internal object ServiceContractShape {
    fun validate(contract: Class<*>) {
        if (IPluginImportCommands::class.java.isAssignableFrom(contract) || IPluginManagementCommands::class.java.isAssignableFrom(contract)) throw ServiceAccessException(PluginFailureCode.Unauthorized)
        contract.methods.forEach { method ->
            val suspended = method.parameterTypes.lastOrNull() == Continuation::class.java
            val result = if (suspended) (method.genericParameterTypes.last() as? ParameterizedType)
                ?.actualTypeArguments?.singleOrNull()?.let(::unbound) else method.genericReturnType
            if (result == null || unsupported(result, suspended)) throw ServiceAccessException(PluginFailureCode.Incompatible)
            val parameters = if (suspended) method.genericParameterTypes.dropLast(1) else method.genericParameterTypes.toList()
            if (authority(result, mutableSetOf()) || parameters.any { authority(it, mutableSetOf()) })
                throw ServiceAccessException(PluginFailureCode.Unauthorized)
        }
    }
    private fun unbound(type: Type): Type = if (type is WildcardType)
        unbound(type.lowerBounds.firstOrNull() ?: type.upperBounds.single()) else type
    private fun raw(type: Type): Class<*>? = when (val value = unbound(type)) {
        is Class<*> -> value
        is ParameterizedType -> value.rawType as? Class<*>
        else -> null
    }
    private fun arguments(type: Type): List<Type> = (unbound(type) as? ParameterizedType)?.actualTypeArguments?.toList().orEmpty()
    private fun unsupported(type: Type, nested: Boolean): Boolean {
        val cls = raw(type) ?: return true
        if (listOf(Job::class.java, Future::class.java, CompletionStage::class.java).any { it.isAssignableFrom(cls) }) return true
        if (Flow::class.java.isAssignableFrom(cls) && (nested || cls != Flow::class.java)) return true
        return arguments(type).any { unsupported(it, true) }
    }
    private fun authority(type: Type, seen: MutableSet<Type>): Boolean {
        if (!seen.add(type)) return false
        val cls = raw(type) ?: return false
        if ((cls.isInterface && cls.name.startsWith("com.modi.connect.core.transports.")) || cls in setOf(
            IServicePublisher::class.java, IServiceResolver::class.java, IResourceScope::class.java,
            IServiceConsumerContext::class.java, IPluginContext::class.java, IBusinessContext::class.java, IPluginImportCommands::class.java,
            IPluginManagementCommands::class.java)) return true
        return cls.genericInterfaces.any { authority(it, seen) } || arguments(type).any { authority(it, seen) }
    }
}
