package com.modi.connect.pluginhosting

import com.modi.connect.core.plugins.PluginId
import java.net.URI
import java.util.Collections
import java.util.Locale

enum class PluginSourceKind { GitHubRepository, NpmPackage, LocalFile }

/** User-selected canonical origin, not authenticated publisher identity. No network or script execution. */
class PluginSource private constructor(val kind: PluginSourceKind, val identity: String) {
    override fun equals(other: Any?): Boolean = other is PluginSource && kind == other.kind && identity == other.identity
    override fun hashCode(): Int = 31 * kind.hashCode() + identity.hashCode()
    companion object {
        fun parse(input: String): PluginSource {
            require(input.length in 1..512 && input == input.trim() && input.none(Char::isISOControl))
            if (input == "local:import") return PluginSource(PluginSourceKind.LocalFile, input)
            if (input.startsWith("npm:")) {
                val name = input.removePrefix("npm:")
                require(Regex("(?:@[a-z0-9][a-z0-9._-]*/)?[a-z0-9][a-z0-9._-]*").matches(name)) { "Invalid npm identity" }
                return PluginSource(PluginSourceKind.NpmPackage, "npm:$name")
            }
            require(Regex("https://github\\.com(?::443)?/[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+/?", RegexOption.IGNORE_CASE).matches(input)) { "Ambiguous raw source identity" }
            val uri = try { URI(input) } catch (error: Exception) { throw IllegalArgumentException("Invalid source identity", error) }
            require(uri.scheme.equals("https", true) && uri.host.equals("github.com", true) && (uri.port == -1 || uri.port == 443) &&
                uri.userInfo == null && uri.rawQuery == null && uri.rawFragment == null && !input.contains('%')) { "Ambiguous source identity" }
            val path = uri.path.trimEnd('/')
            require(Regex("/[A-Za-z0-9_-]+/[A-Za-z0-9_.-]+").matches(path) &&
                path.split('/').none { it == "." || it == ".." } && !path.endsWith(".git", true)) { "Expected repository URL" }
            return PluginSource(PluginSourceKind.GitHubRepository, "https://github.com${path.lowercase(Locale.ROOT)}")
        }
    }
}
data class InstalledPluginBinding(val id: PluginId, val publisher: String, val source: PluginSource) {
    fun validateReplacement(packageDeclaration: PluginPackageDeclaration, replacementSource: PluginSource) {
        require(packageDeclaration.manifest.id == id && packageDeclaration.manifest.publisher == publisher && replacementSource == source) {
            "Installed plugin publisher/source identity cannot be silently replaced"
        }
    }
}
enum class PackageRiskStatus { NotReviewed, NoKnownRisk, RiskDetected, Rejected, Incomplete }
class PackageRiskReview(packageSha256: String, val ruleVersion: String, val coverage: String,
    val status: PackageRiskStatus, findings: List<String>) {
    init {
        require(Regex("[a-fA-F0-9]{64}").matches(packageSha256) && ruleVersion.isNotBlank() && ruleVersion.length <= 128 && coverage.isNotBlank() && coverage.length <= 512)
        require(findings.size <= 128 && findings.all { it.isNotEmpty() && it.length <= 1024 })
    }
    val packageSha256 = packageSha256.lowercase(Locale.ROOT)
    val findings: List<String> = Collections.unmodifiableList(ArrayList(findings))
    val requiresInstallationIsolation: Boolean get() = true
    val requiresOwnedResources: Boolean get() = true
    val provesMaliciousCodeIsolation: Boolean get() = false
    fun requireBoundTo(hash: String) { require(packageSha256.equals(hash, true)) { "Risk evidence describes different bytes" } }
}
