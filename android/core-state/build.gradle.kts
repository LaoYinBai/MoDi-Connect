plugins { id("org.jetbrains.kotlin.jvm"); `java-library` }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies {
    api(project(":core-contracts"))
    api(project(":core-peers"))
    implementation("com.google.code.gson:gson:2.11.0")
    testImplementation("junit:junit:4.13.2")
}

tasks.processTestResources {
    from(rootProject.file("../scripts/architecture/nextcore2-trust-enrollment-vector.json"))
    from(rootProject.file("../scripts/architecture/nextcore2-trust-backup-vector.json"))
}
