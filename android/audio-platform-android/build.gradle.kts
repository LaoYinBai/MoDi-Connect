plugins { id("com.android.library"); id("org.jetbrains.kotlin.android") }
android {
    namespace = "com.modi.connect.audio.platform"
    compileSdk = 36
    defaultConfig { minSdk = 29 }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    kotlinOptions { jvmTarget = "17" }
}
dependencies { api(project(":core-contracts")) }
dependencies { api(project(":audio-plugin")) }
dependencies { testImplementation("junit:junit:4.13.2") }
dependencies { testImplementation(project(":core-runtime")) }
