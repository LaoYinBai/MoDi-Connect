plugins { id("org.jetbrains.kotlin.jvm"); `java-library` }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies {
    // Reuse the pinned existing third-party artifact, not the app's source/runtime.
    implementation(files(rootProject.file("app/libs/concentus-1.0.1.jar")))
    testImplementation("junit:junit:4.13.2")
}
kotlin.sourceSets.getByName("test").kotlin.apply {
    include("**/*.kt")
    srcDir(layout.buildDirectory.dir("generated/legacy-baseline"))
}
val legacyBaseline = tasks.register<Copy>("stageLegacyEncoderBaseline") {
    from(rootProject.file("app/src/main/java/com/modi/connect/audio")) { include("AudioEncoder.kt", "AudioConfig.kt") }
    into(layout.buildDirectory.dir("generated/legacy-baseline"))
}
tasks.named("compileTestKotlin") { dependsOn(legacyBaseline) }
tasks.jar {
    from(rootProject.file("app/libs/concentus-1.0.1.LICENSE.txt")) {
        into("META-INF/modi-audio"); rename { "CONCENTUS-1.0.1-BSD-3-CLAUSE.txt" }
    }
}
