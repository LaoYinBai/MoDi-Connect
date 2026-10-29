plugins { id("org.jetbrains.kotlin.jvm"); `java-library` }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies { api(project(":core-contracts")); testImplementation("junit:junit:4.13.2") }
dependencies { testImplementation(project(":core-runtime")) }
dependencies { testImplementation(project(":transport-lan")) } // fault-isolation tests only; never a production dependency
tasks.test { inputs.file(rootProject.file("../scripts/architecture/nextcore2-p2p-endpoints.tsv")) }
