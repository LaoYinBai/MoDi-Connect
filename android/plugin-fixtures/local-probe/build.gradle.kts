plugins { id("org.jetbrains.kotlin.jvm") }
java { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
kotlin { compilerOptions.jvmTarget.set(org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17) }
dependencies {
    compileOnly(project(":core-contracts"))
    compileOnly("org.jetbrains.kotlinx:kotlinx-coroutines-core:1.9.0")
    implementation(project(":plugin-fixtures:private-probe"))
}
