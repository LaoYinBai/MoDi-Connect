plugins { id("com.android.library"); id("org.jetbrains.kotlin.android") }
android {
    namespace = "com.modi.connect.transports.bluetooth.android"
    compileSdk = 36
    defaultConfig { minSdk = 29; testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner" }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    kotlinOptions { jvmTarget = "17" }
    testOptions { targetSdk = 36 }
}
dependencies { api(project(":transport-bluetooth")) }
dependencies {
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
    androidTestImplementation(project(":core-runtime"))
}
