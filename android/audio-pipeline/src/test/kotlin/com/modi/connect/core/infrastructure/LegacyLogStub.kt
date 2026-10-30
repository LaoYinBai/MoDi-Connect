package com.modi.connect.core.infrastructure

/** Test-only legacy log binding; no production dependency on the app. */
@Suppress("UNUSED_PARAMETER")
object Log { fun e(tag: String, message: String) {} ; fun w(tag: String, message: String) {} }
