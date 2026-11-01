package com.modi.connect.core.plugins

/** Release only this child, awaiting real cleanup. No parent/host-wide Stop authority. */
interface IChildResourceScope {
    val resources: IResourceScope
    suspend fun release()
}
/** Optional capability of the exact scope assigned by the host. */
interface IChildResourceScopeFactory : IResourceScope {
    fun createChild(): IChildResourceScope
}
fun IResourceScope.createChild(): IChildResourceScope = (this as? IChildResourceScopeFactory)?.createChild()
    ?: throw ServiceAccessException(PluginFailureCode.Unavailable)
