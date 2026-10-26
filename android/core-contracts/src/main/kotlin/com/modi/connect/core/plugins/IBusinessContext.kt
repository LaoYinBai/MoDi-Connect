package com.modi.connect.core.plugins

/** Exactly one host-owned business instance/generation; no load-wide or foreign resource scope. */
interface IBusinessContext {
    val request: BusinessInstanceRequest
    val resources: IResourceScope
    val services: IServiceResolver
}
