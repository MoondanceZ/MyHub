import java.io.FileInputStream
import java.util.Properties

plugins {
    id("com.android.application")
    id("kotlin-android")
    id("dev.flutter.flutter-gradle-plugin")
}

val keystoreProperties = Properties()
val keystorePropertiesFile = rootProject.file("key.properties")
if (keystorePropertiesFile.exists()) {
    FileInputStream(keystorePropertiesFile).use { keystoreProperties.load(it) }
}

fun signingProp(propKey: String, envKey: String): String? {
    val fromFile = keystoreProperties.getProperty(propKey)?.trim()
    if (!fromFile.isNullOrEmpty()) return fromFile
    val fromEnv = System.getenv(envKey)?.trim()
    if (!fromEnv.isNullOrEmpty()) return fromEnv
    return null
}

val releaseStoreFilePath = signingProp("storeFile", "ANDROID_KEYSTORE_PATH")
val releaseStorePassword = signingProp("storePassword", "ANDROID_KEYSTORE_PASSWORD")
val releaseKeyAlias = signingProp("keyAlias", "ANDROID_KEY_ALIAS")
val releaseKeyPassword = signingProp("keyPassword", "ANDROID_KEY_PASSWORD")
val releaseStoreFile = releaseStoreFilePath?.let { file(it) }?.takeIf { it.exists() }
val hasReleaseSigning = releaseStoreFile != null &&
    !releaseStorePassword.isNullOrEmpty() &&
    !releaseKeyAlias.isNullOrEmpty() &&
    !releaseKeyPassword.isNullOrEmpty()

// Automatically derive versionName / versionCode from the latest merged v* Git tag (mirrors BeautyGit).
fun resolveGitTagVersion(): Pair<String, Int>? {
    return try {
        val process = ProcessBuilder(
            "git", "-c", "versionsort.suffix=-",
            "tag", "--merged", "HEAD", "--list", "v[0-9]*", "--sort=-v:refname",
        )
            .directory(rootProject.projectDir)
            .redirectErrorStream(true)
            .start()
        val output = process.inputStream.bufferedReader().readText()
        if (process.waitFor() != 0) return null
        val regex = Regex("""^v(\d+)\.(\d+)\.(\d+)(?:-[0-9A-Za-z.-]+)?$""")
        val latestTag = output.lineSequence()
            .map { it.trim() }
            .firstOrNull { regex.matches(it) } ?: return null
        val match = regex.matchEntire(latestTag) ?: return null
        val maj = match.groupValues[1].toInt()
        val min = match.groupValues[2].toInt()
        val pat = match.groupValues[3].toInt()
        if (maj > 255 || min > 99 || pat > 99) return null
        latestTag.removePrefix("v") to (maj * 10000 + min * 100 + pat)
    } catch (_: Exception) {
        null
    }
}

val explicitVersionName = System.getenv("MYHUB_VERSION")?.trim()?.removePrefix("v")?.removePrefix("V")?.takeIf { it.isNotEmpty() }
val explicitVersionCode = System.getenv("MYHUB_BUILD_NUMBER")?.trim()?.toIntOrNull()
val gitTagVersion = if (explicitVersionName == null) resolveGitTagVersion() else null
val resolvedVersionName = explicitVersionName ?: gitTagVersion?.first ?: flutter.versionName
val resolvedVersionCode = explicitVersionCode ?: gitTagVersion?.second ?: flutter.versionCode

android {
    namespace = "com.deskhub.mobile_hub"
    compileSdk = 36
    ndkVersion = flutter.ndkVersion

    compileOptions {
        sourceCompatibility = JavaVersion.VERSION_17
        targetCompatibility = JavaVersion.VERSION_17
    }

    defaultConfig {
        applicationId = "com.deskhub.mobile_hub"
        minSdk = flutter.minSdkVersion
        targetSdk = flutter.targetSdkVersion
        versionCode = resolvedVersionCode
        versionName = resolvedVersionName
    }

    signingConfigs {
        if (hasReleaseSigning) {
            create("release") {
                storeFile = releaseStoreFile
                storePassword = releaseStorePassword
                keyAlias = releaseKeyAlias
                keyPassword = releaseKeyPassword
            }
        }
    }

    buildTypes {
        release {
            signingConfig = if (hasReleaseSigning) {
                signingConfigs.getByName("release")
            } else {
                signingConfigs.getByName("debug")
            }
        }
    }

    lint {
        checkReleaseBuilds = false
        abortOnError = false
    }
}

kotlin {
    compilerOptions {
        jvmTarget = org.jetbrains.kotlin.gradle.dsl.JvmTarget.JVM_17
    }
}

flutter {
    source = "../.."
}
