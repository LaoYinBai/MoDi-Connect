plugins { kotlin("jvm") version "2.1.0" }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies { compileOnly("com.modi.connect:modi-plugin-sdk:${providers.gradleProperty("modiSdkVersion").get()}") }
tasks.jar { archiveFileName.set("plugin-jvm.jar") }

// Explicit Android SDK tooling; no machine-specific paths or downloaded executable build scripts.
tasks.register<JavaExec>("dexPlugin") {
    dependsOn(tasks.jar)
    mainClass.set("com.android.tools.r8.D8")
    classpath = files(providers.gradleProperty("d8Jar"))
    val output = layout.buildDirectory.file("payload/plugin.jar")
    inputs.files(tasks.jar, configurations.compileClasspath)
    inputs.file(providers.gradleProperty("androidJar"))
    outputs.file(output)
    doFirst {
        output.get().asFile.parentFile.mkdirs()
        args = listOf("--min-api", "29", "--lib", providers.gradleProperty("androidJar").get(),
            "--output", output.get().asFile.absolutePath) +
            configurations.compileClasspath.get().files.flatMap { listOf("--classpath", it.absolutePath) } +
            tasks.jar.get().archiveFile.get().asFile.absolutePath
    }
}

// A separate optimized candidate. Keep public entry points; the payload still excludes host SDK/runtime.
tasks.register<JavaExec>("r8Plugin") {
    dependsOn(tasks.jar)
    mainClass.set("com.android.tools.r8.R8")
    classpath = files(providers.gradleProperty("d8Jar"))
    val output = layout.buildDirectory.file("r8-payload/plugin.jar")
    inputs.files(tasks.jar, configurations.compileClasspath, "proguard-rules.pro")
    inputs.file(providers.gradleProperty("androidJar"))
    outputs.file(output)
    doFirst {
        output.get().asFile.parentFile.mkdirs()
        args = listOf("--release", "--min-api", "29", "--lib", providers.gradleProperty("androidJar").get(),
            "--pg-conf", file("proguard-rules.pro").absolutePath, "--output", output.get().asFile.absolutePath) +
            configurations.compileClasspath.get().files.flatMap { listOf("--lib", it.absolutePath) } +
            tasks.jar.get().archiveFile.get().asFile.absolutePath
    }
}
