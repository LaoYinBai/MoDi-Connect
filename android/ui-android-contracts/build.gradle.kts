plugins { id("com.android.library"); id("org.jetbrains.kotlin.android") }
android {
    namespace = "com.modi.connect.ui.android.contracts"
    compileSdk = 36
    defaultConfig { minSdk = 29 }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    kotlinOptions { jvmTarget = "17" }
}
dependencies { api(project(":ui-client-contracts")) }
evaluationDependsOn(":ui-client-contracts")
version = project(":ui-client-contracts").version
