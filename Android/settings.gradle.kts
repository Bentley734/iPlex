pluginManagement {
    repositories {
        google()
        // Google Cloud's documented Maven Central mirror avoids shared-runner
        // Central rate limits while retaining the original repository fallback.
        maven {
            name = "GoogleCloudMavenCentral"
            url = uri("https://maven-central.storage-download.googleapis.com/maven2/")
            mavenContent { releasesOnly() }
        }
        gradlePluginPortal()
        mavenCentral()
    }
}

dependencyResolutionManagement {
    repositoriesMode.set(RepositoriesMode.FAIL_ON_PROJECT_REPOS)
    repositories {
        google()
        maven {
            name = "GoogleCloudMavenCentral"
            url = uri("https://maven-central.storage-download.googleapis.com/maven2/")
            mavenContent { releasesOnly() }
        }
        mavenCentral()
    }
}

rootProject.name = "iPlexAndroid"
include(":app")
