package com.modi.connect.ui.runtime

import com.modi.connect.ui.model.LinkChoice
import com.modi.protocol.LinkType

/** Approved legacy adapter mapping. Public UI models do not consume wire constants. */
val LinkChoice.linkType: Byte get() = when (this) {
    LinkChoice.HOME -> LinkType.WIFI_LAN
    LinkChoice.UNIVERSAL -> LinkType.WIFI_DIRECT
    LinkChoice.BLUETOOTH -> LinkType.BLUETOOTH
    LinkChoice.USB -> LinkType.USB
}
fun LinkChoice.Companion.fromLinkType(value: Byte): LinkChoice? = LinkChoice.entries.firstOrNull { it.linkType == value }
