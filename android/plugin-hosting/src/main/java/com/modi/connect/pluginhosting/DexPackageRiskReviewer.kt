package com.modi.connect.pluginhosting

import android.content.Context
import java.io.File

/** Actual platform metadata checks only. No antivirus/sandbox claim; never uploads samples or executes a constructor. */
object DexPackageRiskReviewer {
    fun review(context: Context, packageSnapshot: PreparedPluginPackage, requireMalwareScan: Boolean = false): PackageRiskReview {
        val coverage = "exact-inventory;DEX-only;bounded-types;duplicate-SDK;entry-name;read-only-code;malware-scan:not-performed"
        return try {
            val declaration = packageSnapshot.packageSnapshot.declaration
            require(declaration.platform == "android-dex")
            val code = declaration.files.filter { it.path.endsWith(".jar") }
            require(code.size == 1) { "This candidate supports one combined DEX artifact" }
            val file = File(packageSnapshot.inventoryDirectory, "payload/${code.single().path}")
            require(file.canonicalPath == file.absolutePath && file.length() == code.single().size && file.length() <= 33554432)
            DexPluginLoader.inspect(context, declaration.manifest.id, declaration.manifest.version,
                file.readBytes(), code.single().sha256, declaration.entryType)
            PackageRiskReview(packageSnapshot.packageSnapshot.sha256, "nc2-dex-metadata.1", coverage,
                if (requireMalwareScan) PackageRiskStatus.Incomplete else PackageRiskStatus.NoKnownRisk,
                if (requireMalwareScan) listOf("requested-malware-scanner-unavailable") else emptyList())
        } catch (error: Exception) {
            PackageRiskReview(packageSnapshot.packageSnapshot.sha256, "nc2-dex-metadata.1", coverage,
                PackageRiskStatus.Rejected, listOf("metadata-rejected:${error.javaClass.simpleName}"))
        }
    }
}
