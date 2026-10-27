plugins { id("org.jetbrains.kotlin.jvm"); `java-library` }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies {
    api(project(":core-contracts"))
    implementation("org.semver4j:semver4j:5.7.0")
    testImplementation("junit:junit:4.13.2")
    testImplementation(project(":core-peers"))
    testImplementation(project(":core-sessions"))
}
tasks.test {
    inputs.file(rootProject.file("../scripts/architecture/nextcore2-version-range-vectors.tsv"))
}
