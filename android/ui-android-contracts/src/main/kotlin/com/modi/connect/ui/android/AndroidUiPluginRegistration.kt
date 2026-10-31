package com.modi.connect.ui.android

import com.modi.connect.core.plugins.PluginManifest
import com.modi.connect.core.plugins.PluginRole

/** Trusted platform composition chooses an admitted bundled UI, not a downloaded-code loader. */
class AndroidUiPluginRegistration(val manifest: PluginManifest, val create: () -> IAndroidUiPlugin) {
    init { require(PluginRole.Ui in manifest.roles) { "UI role is required" } }
}
