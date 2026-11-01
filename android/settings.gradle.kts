pluginManagement {
    repositories {
        google()
        mavenCentral()
        gradlePluginPortal()
        maven { url = uri("https://maven.aliyun.com/repository/public") }
        maven { url = uri("https://maven.aliyun.com/repository/google") }
        maven { url = uri("https://maven.aliyun.com/repository/gradle-plugin") }
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        exclusiveContent {
            forRepository {
                maven {
                    name = "modiProtocolLocal"
                    url = uri("../third_party/modi-protocol/maven")
                    metadataSources {
                        gradleMetadata()
                        mavenPom()
                        artifact()
                    }
                }
            }
            filter {
                includeGroup("com.silvite.modi")
            }
        }
        google()
        mavenCentral()
        maven { url = uri("https://maven.aliyun.com/repository/public") }
        maven { url = uri("https://maven.aliyun.com/repository/google") }
    }
}

rootProject.name = "MoDi"
include(":app")
include(":core-contracts")
include(":protocol-adapter")
include(":ui-client-contracts")
include(":ui-android-contracts")
include(":ui-official")
include(":core-runtime")
include(":core-peers")
include(":core-sessions")
include(":core-state")
include(":transport-lan")
include(":transport-lan-android")
include(":transport-p2p")
include(":transport-p2p-android")
include(":transport-usb")
include(":transport-bluetooth")
include(":transport-bluetooth-android")
include(":audio-pipeline")
include(":audio-plugin")
include(":audio-platform-android")
include(":plugin-hosting")
include(":plugin-fixtures:local-probe")
include(":plugin-fixtures:private-probe")
include(":plugin-fixtures:alternate-ui")
