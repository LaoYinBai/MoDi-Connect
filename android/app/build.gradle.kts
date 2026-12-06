plugins {
    id("com.android.application")
    id("org.jetbrains.kotlin.android")
    id("org.jetbrains.kotlin.plugin.compose")
}

// 发布签名凭据：keystore.properties 与 keystore/*.jks 均在 .gitignore 内，绝不入库。
// 纯 Kotlin stdlib 解析（该 DSL 脚本环境不解析 java.util.Properties）。
val keystoreProperties: Map<String, String> = rootProject.file("keystore.properties")
    .takeIf { it.exists() }
    ?.readLines()
    ?.mapNotNull { line ->
        val trimmed = line.trim()
        if (trimmed.isEmpty() || trimmed.startsWith("#")) null
        else trimmed.split("=", limit = 2).let { it[0].trim() to it.getOrElse(1) { "" }.trim() }
    }
    ?.toMap()
    ?: emptyMap()

val applicationRepositoryRoot = rootProject.projectDir.parentFile
val protocolIntegrationRoot = providers.gradleProperty("modiProtocolIntegrationRoot").orNull?.let { file(it) }
val versionSourceText = applicationRepositoryRoot.resolve("version.json").readText()
fun versionString(name: String): String = Regex("\\\"$name\\\"\\s*:\\s*\\\"([^\\\"]+)\\\"").find(versionSourceText)?.groupValues?.get(1)
    ?: error("version.json is missing string field '$name'")
fun versionNumber(name: String): Int = Regex("\\\"$name\\\"\\s*:\\s*(\\d+)").find(versionSourceText)?.groupValues?.get(1)?.toIntOrNull()
    ?: error("version.json is missing integer field '$name'")
val versionSchema = versionNumber("schemaVersion").also { require(it == 2) { "version.json schemaVersion must be 2" } }
val modiVersion = versionString("version").also {
    require(Regex("^(0|[1-9]\\d*)\\.(0|[1-9]\\d*)\\.(0|[1-9]\\d*)(?:-(beta|rc)\\.(0|[1-9]\\d*))?$").matches(it)) {
        "version.json version must be normalized SemVer with optional beta.N or rc.N"
    }
}
val modiBuild = versionNumber("build").also { require(it > 0) }
val modiLanTarget = providers.gradleProperty("modiLanTarget")
    .orNull
    ?.toBooleanStrictOrNull()
    ?: false
val modiP2pTarget = providers.gradleProperty("modiP2pTarget")
    .orNull
    ?.toBooleanStrictOrNull()
    ?: false
val modiBluetoothTarget = providers.gradleProperty("modiBluetoothTarget")
    .orNull
    ?.toBooleanStrictOrNull()
    ?: false
val modiUsbTarget = providers.gradleProperty("modiUsbTarget")
    .orNull
    ?.toBooleanStrictOrNull()
    ?: false
val modiReleaseIdentity = Regex("-(beta|rc)\\.").find(modiVersion)?.groupValues?.get(1) ?: "stable"
val modiChannel = if (modiReleaseIdentity == "stable") "stable" else "beta"
val modiCommit = runCatching {
    val process = ProcessBuilder("git", "-C", applicationRepositoryRoot.absolutePath, "rev-parse", "--short=7", "HEAD").redirectErrorStream(true).start()
    val output = process.inputStream.bufferedReader().readText().trim().lowercase()
    require(process.waitFor() == 0 && Regex("^[0-9a-f]{7}$").matches(output)); output
}.getOrDefault("unknown")
val protocolArtifactVerifier = applicationRepositoryRoot.resolve("scripts/protocol/Verify-ProtocolArtifacts.ps1")
val repositoryBinaryHygieneVerifier = applicationRepositoryRoot.resolve("scripts/repository/Test-RepositoryBinaryHygiene.ps1")
val fontArtifactVerifier = applicationRepositoryRoot.resolve("scripts/fonts/verify_fonts.py")
val pythonExecutable = providers.environmentVariable("PYTHON").orElse("python").get()
fun ensureToolAvailable(toolName: String, args: List<String>, hint: String) {
    val ok = runCatching {
        val process = ProcessBuilder(listOf(toolName) + args).redirectErrorStream(true).start()
        process.waitFor() == 0
    }.getOrDefault(false)
    if (!ok) {
        throw GradleException("Missing required build tool '$toolName'. $hint")
    }
}

val generatedThirdPartyLegalResources = layout.buildDirectory.dir("generated/third-party-legal-resources")
val verifyRepositoryBinaryHygiene = tasks.register<Exec>("verifyRepositoryBinaryHygiene") {
    group = "verification"
    description = "Rejects tracked release packages, build outputs, and oversized files."
    doFirst {
        ensureToolAvailable("pwsh", listOf("-NoProfile", "-Command", "exit 0"), "Install PowerShell 7 (pwsh) and ensure it is on PATH.")
    }
    workingDir(applicationRepositoryRoot)
    commandLine(
        "pwsh",
        "-NoProfile",
        "-File",
        repositoryBinaryHygieneVerifier.absolutePath,
        "-RepositoryRoot",
        applicationRepositoryRoot.absolutePath,
    )
    inputs.file(repositoryBinaryHygieneVerifier)
    outputs.upToDateWhen { false }
}
val verifyProtocolArtifacts = tasks.register<Exec>("verifyProtocolArtifacts") {
    group = "verification"
    description = "Verifies the pinned Package B protocol binaries before any Android build."
    doFirst {
        ensureToolAvailable("pwsh", listOf("-NoProfile", "-Command", "exit 0"), "Install PowerShell 7 (pwsh) and ensure it is on PATH.")
    }
    workingDir(applicationRepositoryRoot)
    commandLine(
        "pwsh",
        "-NoProfile",
        "-File",
        protocolArtifactVerifier.absolutePath,
        "-RepositoryRoot",
        applicationRepositoryRoot.absolutePath,
    )
    inputs.file(protocolArtifactVerifier)
    inputs.dir(applicationRepositoryRoot.resolve("third_party/modi-protocol"))
    outputs.upToDateWhen { false }
    doLast {
        val vendoredJar = applicationRepositoryRoot.resolve(
            "third_party/modi-protocol/maven/com/silvite/modi/modi-protocol-jvm/0.1.1/modi-protocol-jvm-0.1.1.jar",
        )
        val resolvedJar = configurations.getByName("debugRuntimeClasspath")
            .incoming.artifactView {
                // Resolve the one pinned JAR, not every artifact of Android library projects.
                attributes.attribute(org.gradle.api.artifacts.type.ArtifactTypeDefinition.ARTIFACT_TYPE_ATTRIBUTE, "jar")
                componentFilter { id ->
                    id is org.gradle.api.artifacts.component.ModuleComponentIdentifier &&
                        id.group == "com.silvite.modi" && id.module == "modi-protocol-jvm" && id.version == "0.1.1"
                }
            }
            .files.singleFile
        require(resolvedJar.readBytes().contentEquals(vendoredJar.readBytes())) {
            "Resolved protocol JAR differs from the canonical vendored Package B artifact: $resolvedJar"
        }
    }
}

val verifyFontArtifacts = tasks.register<Exec>("verifyFontArtifacts") {
    group = "verification"
    description = "Verifies the five locked cross-platform UI fonts before any Android build."
    doFirst {
        ensureToolAvailable(pythonExecutable, listOf("--version"), "Install Python 3 and ensure '$pythonExecutable' is on PATH or set PYTHON.")
    }
    workingDir(applicationRepositoryRoot)
    commandLine(
        pythonExecutable,
        fontArtifactVerifier.absolutePath,
        "--repo-root",
        applicationRepositoryRoot.absolutePath,
    )
    inputs.files(
        fontArtifactVerifier,
        applicationRepositoryRoot.resolve("scripts/fonts/collect_characters.py"),
        applicationRepositoryRoot.resolve("scripts/fonts/font-sources.lock.json"),
        applicationRepositoryRoot.resolve("scripts/fonts/extra-characters.txt"),
        applicationRepositoryRoot.resolve("assets/fonts/font-artifacts.lock.json"),
    )
    inputs.dir(applicationRepositoryRoot.resolve("assets/fonts/android-res"))
    outputs.upToDateWhen { false }
}

val prepareThirdPartyLegalResources = tasks.register<Copy>("prepareThirdPartyLegalResources") {
    group = "build setup"
    description = "Stages the pinned Concentus license under a unique APK resource name."
    from(layout.projectDirectory.file("libs/concentus-1.0.1.LICENSE.txt")) {
        rename { "CONCENTUS-1.0.1-BSD-3-CLAUSE.txt" }
    }
    into(generatedThirdPartyLegalResources.map { it.dir("META-INF") })
}

tasks.matching { it.name == "preBuild" }.configureEach {
    dependsOn(verifyRepositoryBinaryHygiene)
    dependsOn(verifyProtocolArtifacts)
    dependsOn(verifyFontArtifacts)
    dependsOn(prepareThirdPartyLegalResources)
}

android {
    if (protocolIntegrationRoot != null) {
        sourceSets.getByName("androidTest").java.setSrcDirs(listOf("src/integrationAndroidTest/java"))
    }
    namespace = "com.modi.connect"
    compileSdk = 36

    defaultConfig {
        applicationId = "com.modi.connect"
        if (protocolIntegrationRoot != null) testInstrumentationRunner = "androidx.test.runner.AndroidJUnitRunner"
        minSdk = 29
        targetSdk = 36
        versionCode = modiBuild
        versionName = modiVersion
        buildConfigField("int", "MODI_BUILD", modiBuild.toString())
        buildConfigField("String", "MODI_COMMIT_SHA", "\"$modiCommit\"")
        buildConfigField("String", "MODI_CHANNEL", "\"$modiChannel\"")
        buildConfigField("String", "MODI_RELEASE_IDENTITY", "\"$modiReleaseIdentity\"")
        buildConfigField("boolean", "LAN_TARGET_ARCHITECTURE", modiLanTarget.toString())
        buildConfigField("boolean", "P2P_TARGET_ARCHITECTURE", modiP2pTarget.toString())
        buildConfigField("boolean", "BLUETOOTH_TARGET_ARCHITECTURE", modiBluetoothTarget.toString())
        buildConfigField("boolean", "USB_TARGET_ARCHITECTURE", modiUsbTarget.toString())
        buildConfigField("boolean", "PROTOCOL_INTEGRATION", (protocolIntegrationRoot != null).toString())
    }

    // 发布签名：keystore 与密码均在 gitignore 内（keystore.properties / keystore/*.jks），绝不入库。
    // 缺少 keystore.properties（新克隆/CI）时跳过签名配置，开发构建不阻塞；
    // 此时 assembleRelease 产出未签名包，正式出包必须在有凭据的环境执行。
    signingConfigs {
        if (keystoreProperties.isNotEmpty()) {
            create("release") {
                storeFile = rootProject.file(keystoreProperties["storeFile"] ?: "")
                storePassword = keystoreProperties["storePassword"] ?: ""
                keyAlias = keystoreProperties["keyAlias"] ?: ""
                keyPassword = keystoreProperties["keyPassword"] ?: ""
            }
        }
    }

    buildTypes {
        if (protocolIntegrationRoot != null) {
            getByName("debug") { applicationIdSuffix = ".protocolintegration" }
        }
        release {
            isMinifyEnabled = false
            proguardFiles(
                getDefaultProguardFile("proguard-android-optimize.txt"),
                "proguard-rules.pro"
            )
            signingConfig = signingConfigs.findByName("release")
        }
    }

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    kotlinOptions {
        jvmTarget = "17"
    }

    buildFeatures {
        compose = true
        buildConfig = true
    }

    sourceSets.getByName("main").resources.srcDir(generatedThirdPartyLegalResources)
}

base { archivesName.set("MoDi-Android-$modiVersion-build$modiBuild") }

val provenanceDir = layout.buildDirectory.dir("generated/build-identity/community")
val generateBuildIdentity = tasks.register("generateBuildIdentity") {
    val json = """{"version":"$modiVersion","build":$modiBuild,"commit":"$modiCommit","channel":"$modiChannel","edition":"community"}"""
    inputs.property("identity", json)
    outputs.dir(provenanceDir)
    doLast {
        val dir = provenanceDir.get().asFile
        dir.mkdirs()
        dir.resolve("modi-build.json").writeText(json)
    }
}
android.sourceSets.getByName("main").assets.srcDir(provenanceDir)
tasks.named("preBuild").configure { dependsOn(generateBuildIdentity) }

androidComponents.beforeVariants(androidComponents.selector().withBuildType("release")) { variant ->
    if (protocolIntegrationRoot != null) variant.enable = false
}

dependencies {
    implementation(project(":core-contracts"))
    implementation(project(":protocol-adapter"))
    if (protocolIntegrationRoot != null) {
        debugImplementation(files(protocolIntegrationRoot.resolve("candidate/modi-protocol-android-0.2.0-alpha.1.aar")))
    }
    implementation(project(":transport-lan-android"))
    implementation(project(":transport-usb"))
    implementation(project(":transport-bluetooth-android"))
    implementation(project(":transport-p2p-android"))
    implementation(project(":core-runtime"))
    implementation(project(":core-peers"))
    implementation(project(":core-state"))
    implementation(project(":plugin-hosting"))
    implementation(project(":core-sessions"))
    implementation(project(":ui-client-contracts"))
    implementation(project(":ui-android-contracts"))
    implementation(project(":ui-official"))
    implementation(project(":audio-pipeline"))
    implementation(project(":audio-platform-android"))
    // Package B: verified binary from the repository-local exclusive Maven source.
    testImplementation("com.silvite.modi:modi-protocol-jvm:0.1.1")

    // Compose BOM
    val composeBom = platform("androidx.compose:compose-bom:2024.12.01")
    implementation(composeBom)

    // Compose UI
    implementation("androidx.compose.ui:ui")
    implementation("androidx.compose.ui:ui-graphics")
    implementation("androidx.compose.ui:ui-tooling-preview")
    implementation("androidx.compose.material3:material3")
    implementation("androidx.compose.material:material-icons-extended")

    // Activity + Compose 集成
    implementation("androidx.activity:activity-compose:1.9.3")

    // Lifecycle
    implementation("androidx.lifecycle:lifecycle-runtime-ktx:2.8.7")
    implementation("androidx.lifecycle:lifecycle-runtime-compose:2.8.7")

    // Core
    implementation("androidx.core:core-ktx:1.15.0")

    // CameraX（扫码用）
    val cameraxVersion = "1.5.0"
    implementation("androidx.camera:camera-core:$cameraxVersion")
    implementation("androidx.camera:camera-camera2:$cameraxVersion")
    implementation("androidx.camera:camera-lifecycle:$cameraxVersion")
    implementation("androidx.camera:camera-view:$cameraxVersion")

    // MLKit Barcode Scanning（二维码解析）
    implementation("com.google.mlkit:barcode-scanning:17.3.0")

    // Debug tooling
    testImplementation("junit:junit:4.13.2")
    testImplementation(project(":plugin-fixtures:alternate-ui"))
    testImplementation("org.jetbrains.kotlinx:kotlinx-coroutines-test:1.9.0")
    if (protocolIntegrationRoot != null) {
        androidTestImplementation("androidx.test:runner:1.6.2")
        androidTestImplementation("junit:junit:4.13.2")
    } else {
        androidTestImplementation(composeBom)
        androidTestImplementation("androidx.compose.ui:ui-test-junit4")
    }
    debugImplementation("androidx.compose.ui:ui-tooling")
    debugImplementation("androidx.compose.ui:ui-test-manifest")
}

val verifyProtocolIntegrationTestHost = protocolIntegrationRoot?.let { root ->
    tasks.register<Exec>("verifyProtocolIntegrationTestHost") {
        commandLine(
            "pwsh", "-NoProfile", "-File", applicationRepositoryRoot.resolve("scripts/protocol/Verify-IntegrationProtocolCandidate.ps1"),
            "-CandidateRoot", root.absolutePath,
            "-ManifestSha256", providers.gradleProperty("modiProtocolIntegrationManifestSha256").get(),
            "-VerifyJvmTestHost",
        )
    }
}

// Candidate contract evidence is external test input, not production resources.
// A changed vector/API snapshot must rerun tests rather than reuse an UP-TO-DATE result.
tasks.withType<org.gradle.api.tasks.testing.Test>().configureEach {
    if (protocolIntegrationRoot != null) {
        val jvm = protocolIntegrationRoot.resolve("jvm")
        dependsOn(verifyProtocolIntegrationTestHost)
        inputs.files(jvm.resolve("modi_protocol.dll"), jvm.resolve("modi_protocol_jni.dll"))
        systemProperty("java.library.path", jvm.absolutePath)
    }
    systemProperty("modi.protocol.integration", protocolIntegrationRoot != null)
    dependsOn(":core-contracts:jar", ":plugin-fixtures:local-probe:jar", ":plugin-fixtures:private-probe:jar")
    inputs.files(
        applicationRepositoryRoot.resolve("scripts/architecture/nextcore2-plugin-vectors.tsv"),
        applicationRepositoryRoot.resolve("scripts/architecture/nextcore2-android-api.txt"),
        applicationRepositoryRoot.resolve("plugin-api.props"),
        applicationRepositoryRoot.resolve("android/plugin-hosting/src/main/java/com/modi/connect/pluginhosting/DexPluginLoader.kt"),
        project(":core-contracts").layout.buildDirectory.file("libs/core-contracts.jar"),
    )
    inputs.property("writeCandidateApi", providers.environmentVariable("MODI_WRITE_CANDIDATE_API").orElse("0"))
}
