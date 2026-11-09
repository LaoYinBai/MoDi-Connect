plugins { id("com.android.library"); id("org.jetbrains.kotlin.android"); id("org.jetbrains.kotlin.plugin.compose"); id("org.jetbrains.kotlin.plugin.serialization") }
android {
    namespace = "com.modi.connect.ui.android.contracts"
    compileSdk = 36
    defaultConfig { minSdk = 29 }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    kotlinOptions { jvmTarget = "17" }
    buildFeatures { compose = true }
}
dependencies {
    api(project(":ui-client-contracts"))
    api("org.jetbrains.kotlinx:kotlinx-serialization-json:1.7.3")
    api(platform("androidx.compose:compose-bom:2024.12.01"))
    api("androidx.compose.runtime:runtime")
    testImplementation("junit:junit:4.13.2")
}
evaluationDependsOn(":ui-client-contracts")
version = project(":ui-client-contracts").version
