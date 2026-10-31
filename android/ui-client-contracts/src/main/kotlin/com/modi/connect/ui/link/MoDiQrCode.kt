package com.modi.connect.ui.link

/** Scanned candidate data, not automatic trust. Never log the complete token or password. */
data class MoDiQrCode(val transport: String, val deviceName: String, val token: String,
    val ssid: String = "", val pass: String = "", val host: String = "")
