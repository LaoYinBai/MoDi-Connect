plugins {
    id("com.android.library")
    id("org.jetbrains.kotlin.android")
}

android {
    namespace = "com.modi.connect.pluginhosting"
    compileSdk = 36
    defaultConfig {
        minSdk = 29
        testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
    }
    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }
    kotlinOptions { jvmTarget = "17" }
    testOptions { targetSdk = 36 }
    sourceSets.getByName("androidTest").assets.srcDir(layout.buildDirectory.dir("generated/probe-assets"))
    // The existing device suite exercises the same Keystore wrapper as the application.
    sourceSets.getByName("androidTest").java.srcDir(rootProject.file("app/src/main/java/com/modi/connect/platform/storage"))
    sourceSets.getByName("androidTest").java.srcDir(rootProject.file("app/src/main/java/com/modi/connect/platform/time"))
}

dependencies {
    implementation(project(":core-contracts"))
    implementation(project(":core-runtime"))
    implementation("com.squareup.okhttp3:okhttp:4.12.0")
    testImplementation("junit:junit:4.13.2")
    androidTestImplementation(project(":core-runtime"))
    androidTestImplementation(project(":core-peers"))
    androidTestImplementation(project(":core-sessions"))
    androidTestImplementation(project(":core-state"))
    androidTestImplementation(project(":transport-lan"))
    androidTestImplementation(project(":transport-lan-android"))
    androidTestImplementation(project(":transport-p2p"))
    androidTestImplementation(project(":transport-usb"))
    androidTestImplementation(project(":audio-pipeline"))
    androidTestImplementation(project(":audio-platform-android"))
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
}

fun registerProbeDex(name: String, outputName: String, includeSdk: Boolean) = tasks.register<JavaExec>(name) {
    dependsOn(":core-contracts:jar", ":plugin-fixtures:local-probe:jar", ":plugin-fixtures:private-probe:jar")
    val sdk = providers.environmentVariable("ANDROID_HOME").map(::file)
    val plugin = project(":plugin-fixtures:local-probe").layout.buildDirectory.file("libs/local-probe.jar")
    val privateDependency = project(":plugin-fixtures:private-probe").layout.buildDirectory.file("libs/private-probe.jar")
    val contracts = project(":core-contracts").layout.buildDirectory.file("libs/core-contracts.jar")
    val destination = layout.buildDirectory.file("generated/probe-assets/probe/$outputName")
    inputs.files(plugin, privateDependency, contracts)
    outputs.file(destination)
    mainClass.set("com.android.tools.r8.D8")
    classpath = files(sdk.map { it.resolve("build-tools/37.0.0/lib/d8.jar") })
    doFirst {
        destination.get().asFile.parentFile.mkdirs()
        val parameters = mutableListOf("--min-api", "29", "--lib", sdk.get().resolve("platforms/android-36/android.jar").absolutePath,
            "--output", destination.get().asFile.absolutePath)
        if (!includeSdk) parameters.addAll(listOf("--classpath", contracts.get().asFile.absolutePath))
        parameters.add(plugin.get().asFile.absolutePath)
        parameters.add(privateDependency.get().asFile.absolutePath)
        if (includeSdk) parameters.add(contracts.get().asFile.absolutePath)
        setArgs(parameters)
    }
}
val dexProbe = registerProbeDex("dexProbe", "plugin.jar", false)
val dexDuplicateSdkProbe = registerProbeDex("dexDuplicateSdkProbe", "duplicate-sdk.jar", true)
val packageSourceVectors = tasks.register<Copy>("packageSourceVectors") {
    from(rootProject.file("../scripts/architecture/nextcore2-package-source-vectors.tsv"))
    into(layout.buildDirectory.dir("generated/probe-assets/contracts"))
}
tasks.matching { it.name == "mergeDebugAndroidTestAssets" }.configureEach { dependsOn(dexProbe, dexDuplicateSdkProbe, packageSourceVectors) }
