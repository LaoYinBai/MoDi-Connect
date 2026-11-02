plugins { id("com.android.library"); id("org.jetbrains.kotlin.android") }
android {
    namespace = "com.modi.connect.transports.lan.android"
    compileSdk = 36
    defaultConfig { minSdk = 29 }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    kotlinOptions { jvmTarget = "17" }
}
dependencies { api(project(":transport-lan")); testImplementation(project(":core-runtime")); testImplementation("junit:junit:4.13.2") }
