package com.modi.connect.runtime

import org.semver4j.Semver
import org.semver4j.RangesListFactory

/** Bounded common NPM-style constraints via semver4j. Never App version order or a home-grown range parser. */
object PluginVersionRange {
    // Lexical guard only; operators and range semantics remain the mature library's responsibility.
    private val token = Regex("(?:[<>=~^]{0,2}[vV]?(?:[0-9]+|[xX*])(?:\\.(?:[0-9]+|[xX*])){0,2}(?:-[0-9A-Za-z.-]+)?(?:\\+[0-9A-Za-z.-]+)?|[<>=~^]{1,2}|-|\\|\\|)")
    fun isValidRange(range: String?): Boolean {
        if (range == null || range.length !in 1..256 || range != range.trim() || range.any(Char::isISOControl) ||
            range.any { it in "!&[]()" } || Regex("(?<!\\|)\\|(?!\\|)").containsMatchIn(range)) return false
        if (range.split(Regex("\\s+")).any { !token.matches(it) }) return false
        return try { RangesListFactory.create(range).get().isNotEmpty() } catch (_: IllegalArgumentException) { false }
    }
    fun matches(range: String?, version: String?): Boolean {
        if (range == null || version == null || range.length !in 1..256 || version.length !in 1..128 ||
            range != range.trim() || version != version.trim() || range.any(Char::isISOControl) || version.any(Char::isISOControl) ||
            range.any { it in "!&[]()" } || Regex("(?<!\\|)\\|(?!\\|)").containsMatchIn(range) || version.startsWith('v')) return false
        if (!isValidRange(range)) return false
        return try {
            val parsed = Semver(version)
            parsed.version == version && parsed.satisfies(range)
        } catch (_: IllegalArgumentException) { false }
    }
}
