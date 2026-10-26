pluginManagement { repositories { gradlePluginPortal(); mavenCentral() } }
dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        exclusiveContent {
            forRepository { maven { url = uri(providers.gradleProperty("modiSdkRepository").get()) } }
            filter { includeGroup("com.modi.connect") }
        }
        mavenCentral()
    }
}
rootProject.name = "modi-plugin-samples"
