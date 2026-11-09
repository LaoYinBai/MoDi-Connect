package com.modi.connect.ui.android

import com.modi.connect.update.IEditionUpdateCapability

/** Edition-scoped borrowed update commands/state. No updater construction, credentials or backend shutdown. */
interface IEditionAndroidUiPlatform : IAndroidUiPlatform {
    val updates: IEditionUpdateCapability
}
