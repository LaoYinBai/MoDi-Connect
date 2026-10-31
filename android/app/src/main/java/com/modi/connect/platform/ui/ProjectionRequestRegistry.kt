package com.modi.connect.platform.ui

import com.modi.connect.ui.runtime.LinkStartRequest

/** Native preparation correlation only. Equal-looking handles are not interchangeable. */
internal class ProjectionRequestRegistry<T : Any> {
    private var handle: T? = null
    private var target: LinkStartRequest? = null
    @Synchronized fun register(request: T, expected: LinkStartRequest) {
        check(handle == null) { "A capture permission request is already pending" }
        handle = request; target = expected
    }
    @Synchronized fun take(request: T): LinkStartRequest? {
        if (handle !== request) return null
        val result = target; handle = null; target = null; return result
    }
    @Synchronized fun cancel(request: T): Boolean {
        if (handle !== request) return false
        handle = null; target = null; return true
    }
    @Synchronized fun hasPending() = handle != null
}
