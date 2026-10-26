package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PluginSourceMetadataTest {
    @Test fun githubUsesUniquePlatformAssetAndCanonicalVersion() {
        val body = """{"tag_name":"v0.2.0-beta.1","draft":false,"assets":[
            {"name":"modi-plugin-android-dex.zip","browser_download_url":"https://example.org/android.zip","digest":"sha256:${"a".repeat(64)}"},
            {"name":"modi-plugin-windows-managed.zip","browser_download_url":"https://example.org/windows.zip","digest":"sha256:${"b".repeat(64)}"}]}"""
        val resolved = PluginSourceMetadataClient.parse(PluginSource.parse("https://github.com/community/plugin"), "android-dex", body.toByteArray())
        assertEquals("0.2.0-beta.1", resolved.version); assertEquals("a".repeat(64), resolved.sha256)
    }
    @Test fun npmOnlyReadsNativeArtifactDeclarationNotInstallScriptsOrTarball() {
        val body = """{"name":"@community/plugin","version":"0.2.0","scripts":{"install":"must-never-run"},
            "dist":{"tarball":"https://example.org/ignored.tgz"},"modiPlugin":{"artifacts":{"android-dex":
            {"url":"https://example.org/native.zip","sha256":"${"a".repeat(64)}"}}}}"""
        val resolved = PluginSourceMetadataClient.parse(PluginSource.parse("npm:@community/plugin"), "android-dex", body.toByteArray())
        assertEquals("/native.zip", resolved.downloadUri.path)
    }
    @Test fun draftDuplicateOrMissingMetadataNeverGuessesPayload() {
        for (body in listOf("""{"tag_name":"v0.2.0","draft":true,"assets":[]}""",
            """{"tag_name":"v0.2.0","draft":false,"assets":[]}""", """{"tag_name":"v0.2.0","tag_name":"v9.0.0","assets":[]}"""))
            assertThrows(IllegalArgumentException::class.java) { PluginSourceMetadataClient.parse(PluginSource.parse("https://github.com/community/plugin"), "android-dex", body.toByteArray()) }
    }
}
