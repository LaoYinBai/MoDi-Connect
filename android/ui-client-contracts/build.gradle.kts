plugins { id("org.jetbrains.kotlin.jvm"); `java-library` }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies { api(project(":core-contracts")); testImplementation("junit:junit:4.13.2") }
evaluationDependsOn(":core-contracts")
group = "com.modi.connect"
version = project(":core-contracts").version
tasks.jar {
    archiveFileName.set("ui-client-contracts.jar")
    manifest.attributes("Implementation-Version" to version.toString())
    from(rootProject.file("../LICENSE")) { into("META-INF") }
    from("README.md") { into("META-INF/modi-ui") }
}
