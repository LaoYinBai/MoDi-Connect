package com.modi.connect

import java.io.File
import org.junit.Assert.assertTrue
import org.junit.Test

class UserSupportContentTest {
    @Test
    fun profileContentIsBundledForEveryOfflineEntry() {
        listOf("Stories.md", "Sponsors.md", "TechnicalSupport.md").forEach { name ->
            val content = repositoryFile("android/app/src/main/assets/content/$name").readText()
            assertTrue("Bundled profile content is too short: $name", content.length > 100)
        }
    }



    private fun repositoryFile(relativePath: String): File {
        var directory: File? = File(requireNotNull(System.getProperty("user.dir"))).absoluteFile
        while (directory != null) {
            val candidate = File(directory, relativePath)
            if (candidate.isFile) return candidate
            directory = directory.parentFile
        }
        error("Cannot locate repository file: $relativePath")
    }
}
