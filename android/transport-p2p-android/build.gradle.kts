plugins { id("com.android.library"); id("org.jetbrains.kotlin.android") }
android {
    namespace = "com.modi.connect.transports.p2p.android"
    compileSdk = 36
    defaultConfig { minSdk = 29; testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner" }
    compileOptions { sourceCompatibility = JavaVersion.VERSION_17; targetCompatibility = JavaVersion.VERSION_17 }
    kotlinOptions { jvmTarget = "17" }
    testOptions { targetSdk = 36 }
}
dependencies {
    api(project(":transport-p2p"))
    testImplementation(project(":core-runtime"))
    testImplementation("junit:junit:4.13.2")
    androidTestImplementation("androidx.test:runner:1.6.2")
    androidTestImplementation("androidx.test.ext:junit:1.2.1")
}
