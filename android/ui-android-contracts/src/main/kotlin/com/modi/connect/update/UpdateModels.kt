package com.modi.connect.update

import kotlinx.serialization.SerialName
import kotlinx.serialization.Serializable

@Serializable
data class UpdatePackage(val fileName: String, val sizeBytes: Long, val sha256: String, val downloadUrl: String)

@Serializable
data class PlatformUpdate(
    val versionName: String,
    val versionCode: Long,
    val minIncrementalVersion: String,
    val minSupportedVersion: String,
    val forceUpdate: Boolean,
    val releaseDateUtc: String,
    val notes: List<String>,
    @SerialName("package") val packageInfo: UpdatePackage,
    val commitSha: String? = null,
    val treeSha256: String? = null,
)

@Serializable
data class UpdateManifest(
    val schemaVersion: Int,
    val channel: String,
    val windows: PlatformUpdate,
    val android: PlatformUpdate,
    val signature: String,
)

