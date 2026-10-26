package com.modi.connect.pluginhosting

import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import org.junit.Assert.*
import org.junit.Test
import org.junit.runner.RunWith

@RunWith(AndroidJUnit4::class)
class PackageAdmissionTest {
    @Test fun sharedSourceVectorsMatchWindowsBindingRules() {
        val lines = InstrumentationRegistry.getInstrumentation().context.assets
            .open("contracts/nextcore2-package-source-vectors.tsv").bufferedReader().use { it.readLines() }
            .filter { it.isNotEmpty() && !it.startsWith('#') }
        assertEquals(18, lines.size)
        for (line in lines) {
            val fields = line.split('\t')
            if (fields[0] == "reject") assertThrows(IllegalArgumentException::class.java) { PluginSource.parse(fields[1]) }
            else {
                val source = PluginSource.parse(fields[1])
                assertEquals(fields[2], source.kind.name); assertEquals(fields[3], source.identity)
            }
        }
    }
    private fun declaration(extra: String = "", version: String = "0.1.0", path: String = "plugin.jar") = """
        {"schemaVersion":1,"id":"community.test","publisher":"community.publisher","version":"$version",
         "apiRange":"*","platform":"android-dex","roles":["business"],"deployment":"single-end",
         "entry":{"assembly":"local-probe","type":"com.modi.probe.local.LocalProbePlugin"},
         "files":[{"path":"$path","size":100,"sha256":"${"a".repeat(64)}"}]$extra}
    """.trimIndent().toByteArray()

    @Test fun staticParseCannotLoadEntryOrInstallPeer() {
        val parsed = PluginPackageDeclaration.parse(declaration())
        assertEquals("community.test", parsed.manifest.id.value)
        assertEquals("com.modi.probe.local.LocalProbePlugin", parsed.entryType)
        assertEquals(1, parsed.files.size)
        assertTrue(parsed.manifest.remoteRequirements.isEmpty())
    }

    @Test fun duplicateUnknownAndUnicodeEquivalentFieldsAreRejected() {
        for (extra in listOf(",\"schemaVersion\":1", ",\"install\":\"run-command\"", ",\"\\u0069d\":\"other.id\""))
            assertThrows(IllegalArgumentException::class.java) { PluginPackageDeclaration.parse(declaration(extra)) }
    }

    @Test fun traversalScriptsAndWindowsReservedNamesAreRejectedOnAndroidToo() {
        for (path in listOf("../escape.jar", "D:/absolute.jar", "nested\\\\escape.jar", "x.jar:stream", "plugin.ps1", "CON.jar", "folder./x.jar"))
            assertThrows(IllegalArgumentException::class.java) { PluginPackageDeclaration.parse(declaration(path = path)) }
    }

    @Test fun publisherAndSourceCannotSilentlyReplaceInstalledIdentity() {
        val parsed = PluginPackageDeclaration.parse(declaration())
        val source = PluginSource.parse("https://github.com/example/plugin")
        val binding = InstalledPluginBinding(parsed.manifest.id, parsed.manifest.publisher, source)
        binding.validateReplacement(parsed, PluginSource.parse("https://github.com/Example/Plugin/"))
        assertThrows(IllegalArgumentException::class.java) { binding.validateReplacement(parsed, PluginSource.parse("https://github.com/other/plugin")) }
        val other = PluginPackageDeclaration.parse(String(declaration()).replace("community.publisher", "other.publisher").toByteArray())
        assertThrows(IllegalArgumentException::class.java) { binding.validateReplacement(other, source) }
    }

    @Test fun credentialAndAmbiguousSourcesAreRejected() {
        for (source in listOf("https://user:secret@github.com/example/plugin", "https://github.com/example/plugin?access_token=hidden",
            "http://github.com/example/plugin", "https://github.com/example/plugin/tree/main",
            "https://github.com/a/../example/plugin", "https://github.com/example\\plugin"))
            assertThrows(IllegalArgumentException::class.java) { PluginSource.parse(source) }
    }

    @Test fun knownRiskResultCannotWaiveIsolationOrSurviveByteChange() {
        val review = PackageRiskReview("a".repeat(64), "rules.1", "static-dex-metadata", PackageRiskStatus.NoKnownRisk, emptyList())
        review.requireBoundTo("a".repeat(64))
        assertTrue(review.requiresInstallationIsolation); assertTrue(review.requiresOwnedResources)
        assertFalse(review.provesMaliciousCodeIsolation)
        assertThrows(IllegalArgumentException::class.java) { review.requireBoundTo("b".repeat(64)) }
    }

    @Test fun pluginSemverIdentityIsGenericAndCanonical() {
        for (version in listOf("1.0.0-alpha.1+source.7", "1.0.0-beta.10"))
            assertEquals(version, PluginPackageDeclaration.parse(declaration(version = version)).manifest.version)
        for (version in listOf("v1.0.0", "1.0.0\\n", "1.0.0-01", "1.00.0"))
            assertThrows(IllegalArgumentException::class.java) { PluginPackageDeclaration.parse(declaration(version = version)) }
    }

    @Test fun malformedUtf8AndMultipleRootsCannotChangeReviewedMeaning() {
        assertThrows(IllegalArgumentException::class.java) { PluginPackageDeclaration.parse(declaration() + declaration()) }
        assertThrows(IllegalArgumentException::class.java) { PluginPackageDeclaration.parse(byteArrayOf(0xc3.toByte(), 0x28)) }
    }
}
