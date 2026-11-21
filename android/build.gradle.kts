plugins {
    id("com.android.application") version "8.7.3" apply false
    id("com.android.library") version "8.7.3" apply false
    id("org.jetbrains.kotlin.android") version "2.1.0" apply false
    id("org.jetbrains.kotlin.jvm") version "2.1.0" apply false
    id("org.jetbrains.kotlin.plugin.compose") version "2.1.0" apply false
    id("org.jetbrains.kotlin.plugin.serialization") version "2.1.0" apply false
}

providers.gradleProperty("modiProtocolIntegrationRoot").orNull?.let {
    val output = file(providers.gradleProperty("modiProtocolIntegrationOutput").get())
    require(!output.toPath().startsWith(rootDir.toPath())) {
        "The local protocol integration profile requires artifacts outside the Android source tree."
    }
    val projectCache = gradle.startParameter.projectCacheDir
    require(projectCache != null && projectCache.toPath().startsWith(output.toPath())) {
        "The local protocol integration profile requires --project-cache-dir inside its artifacts output."
    }
    allprojects {
        layout.buildDirectory.set(output.resolve(name))
    }
}
