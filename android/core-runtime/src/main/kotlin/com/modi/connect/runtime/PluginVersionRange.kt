package com.modi.connect.runtime

import org.semver4j.Semver
import org.semver4j.RangesListFactory

/** Bounded common NPM-style constraints via semver4j. Never App version order or a home-grown range parser. */
object PluginVersionRange {
    fun isValidRange(range: String?): Boolean {
        if (range == null || range.length !in 1..256 || range != range.trim() || range.any(Char::isISOControl) ||
            range.any { it in "!&[]()" } || Regex("(?<!\\|)\\|(?!\\|)").containsMatchIn(range)) return false
        return try { RangesListFactory.create(range); true } catch (_: IllegalArgumentException) { false }
    }
    fun matches(range: String?, version: String?): Boolean {
        if (range == null || version == null || range.length !in 1..256 || version.length !in 1..128 ||
            range != range.trim() || version != version.trim() || range.any(Char::isISOControl) || version.any(Char::isISOControl) ||
            range.any { it in "!&[]()" } || Regex("(?<!\\|)\\|(?!\\|)").containsMatchIn(range) || version.startsWith('v')) return false
        return try {
            val parsed = Semver(version)
            parsed.version == version && parsed.satisfies(range)
        } catch (_: IllegalArgumentException) { false }
    }
}
