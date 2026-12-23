# iPlex Android preview

Native Kotlin and Jetpack Compose application for Android phones and tablets,
with a minimum of Android 8.0 (API 26). The application uses Media3 for playback
and shares the existing Tool Drive catalog. The dark Prismatic Note artwork is
the fixed launcher icon.

The preview package is `net.bentley734.iplex.preview`, version
`0.1.60-android-preview` (160001). It installs separately from a future stable
`net.bentley734.iplex` application. Preview APKs use the Android development
signing certificate; they are separate from the stable four-platform release.

## Included in the preview

- Four-character Plex PIN linking through **plex.tv/link**, with credentials encrypted using Android Keystore.
- Plex server and library selection; albums, artists, tracks, audio playlists, movies, seasons, and episodes; search and paged browsing.
- Native background music playback with queue navigation, seeking, audio focus, headphone disconnect handling, notification controls, and lock screen controls.
- Native video playback with **Use Compatibility Mode** for a Plex H.264/AAC stream when needed. Compatibility playback requires transcoding on the server.
- Liquid Glass and Liquid Glass OLED themes, custom text/accent colors, and the Prismatic Note Dark icon.
- The bundled Tool Drive concert catalog, search, recording selection, and live audio streaming.

- **Continue Watching** reads in-progress movies and episodes from the selected Plex library. Video playback resumes from Plex, reports every five seconds and on pause, seek and stop, and marks completed titles watched. Use × to dismiss a card on Plex. Timeline writes are best effort and require a reachable server.
- **Continue Listening** keeps the last playable position in each Plex music library and one Tool Drive recording on this device. Tap to reload the album, playlist or recording and seek to the saved track. Use × to dismiss it. Disconnecting Plex clears its listening positions.
- **iStream** is the last navigation item, directly after **Downloads**. Discover movies and TV through Cinemeta and anime through AniList, or save titles to a device watchlist. Opening a title checks matching libraries on the connected iPlex server, putting Plex results first. Episodes use season and episode numbers. Ambiguous matches and titles with incomplete metadata may need to be opened from Library.
- Optionally provide a trusted HTTPS stream add-on manifest for the current session. This sends public title and episode IDs to the add-on. The Android client accepts direct HTTPS media URLs and does not resolve torrents or protected websites.
- **Downloads** stores eligible single-file MP4, M4V, MOV, WebM and MKV videos privately in the app. Choose the download icon beside an iStream source. Plex downloads require the server to advertise sync permission. Keep the app running while saving. Adaptive playlists cannot be saved. A single download is limited to just under 2 GiB. Delete downloads from the Downloads screen before switching users on a shared device.
- **PiP** on supported devices uses the video aspect ratio and moves the library task into the background.
- **iStream buffering** requests eight seconds of startup buffer, twelve after a stall, and reads ahead toward three minutes with a 128 MiB buffer target. Media3 may start earlier for short clips or when it reaches its byte target. On unmetered networks, direct MP4, MOV, MKV and WebM streams with known lengths continue downloading while Media3 plays or pauses. The player reads from the same response and reuses buffered bytes for seeks. A private rolling file holds at most 2 GiB or half the available space, leaving at least 512 MiB free. Closing the player or switching to Compatibility Mode cancels the transfer and removes the temporary file. Adaptive playlists, metered connections and devices low on storage use standard in-memory buffering. Streaming can consume mobile data.

Equalizer controls, the classic mini-player skins, and Android TV support have not been ported. A Play Store release and stable signed APK update channel require a production signing setup. Development APK certificates can change between CI runs, so a later preview may require uninstalling the earlier preview before installation.

## Build locally

Install JDK 17 and the Android SDK, including `platforms;android-36` and
`build-tools;36.0.0`. Set `ANDROID_HOME` to the SDK directory, or add its path as
`sdk.dir` in an untracked `local.properties` file. From this directory:

```sh
bash ./gradlew :app:testDebugUnitTest :app:lintDebug :app:assembleDebug
```

On Windows, use `gradlew.bat` with the same arguments. The APK is written to
`app/build/outputs/apk/debug/app-debug.apk`. Building does not install the app.
The offline `DiskAheadTest` suite checks stream eligibility, storage limits, read-ahead
while paused, seek reuse, rollover, truncated responses and cancellation.

The checked-in Gradle 8.13 wrapper verifies the distribution SHA-256. Build
dependencies are pinned: AGP 8.13.2, Kotlin and Compose compiler 2.2.21,
Compose BOM 2025.10.01, Activity 1.11.0, Lifecycle 2.9.4, Coil 2.7.0,
Coroutines 1.10.2, OkHttp 4.12.0, and Media3 1.11.1. Java bytecode targets
JDK 17; compile and target SDK are 36.

Dependency and plugin resolution use Google's Maven repository and
[Google Cloud's documented Maven Central mirror](https://docs.cloud.google.com/docs/buildpacks/java#google_cloud_hosted_maven_central_mirror),
with Maven Central retained as a fallback. This avoids Maven Central HTTP 429
rate limits seen on shared CI runners. Plugin markers can still resolve from
the Gradle Plugin Portal. Dependency versions and HTTPS verification are unchanged.

The `prepareToolDriveCatalog` Gradle task copies the current
`ToolDrive/Mobile/ToolDrive/catalog.json` into generated build assets before
compilation. The catalog is not duplicated in this source tree.

## Offline checks

Run `./gradlew :app:testDebugUnitTest` after dependencies are available. `StreamCatalogTest` uses local JSON fixtures to check Plex-first ordering, conflicting identifiers, anime names and years, watchlist serialization, HTTPS add-on filtering, and watch progress commands. The phone and tablet smoke tests also check the new navigation and empty Downloads state. They do not need a Plex account.

## GitHub development builds

The **Android development builds** workflow runs on Android pull requests,
Android changes pushed to `main`, and manual dispatch. It runs JVM tests,
Android lint, and builds the application and instrumentation APKs. Before uploading, it verifies the package
identity and version, SDK levels, permissions, disabled backups and cleartext
traffic, development signature, archive integrity, and bundled catalog source.

Download the **iPlex-Android-Preview** Actions artifact to obtain
`iPlex.Android.Preview.apk`, `iPlex.Android.validation.json`, and `SHA256SUMS`.
Test and lint reports are retained separately. The workflow does not publish
or modify GitHub releases.

After the build passes, separate Android 15 emulator jobs run the Compose
instrumentation tests on a Pixel 6 phone and Pixel Tablet profile. These tests
install the exact verified application APK from the build job, alongside its
matching test APK. They use KVM acceleration on the Linux CI runner and do not
require Plex credentials.
They also resolve a public Tool Drive recording and check actual Media3 playback,
pause/resume, seeking, and continued playback with the activity in the background.
That bounded live playback check requires the public Tool Drive service to be reachable.

Plex credentials stay in native application storage, and backups are disabled.
The app requests no storage permission and allows HTTPS connections only.

## Build references

- [AGP 8.13 compatibility](https://developer.android.com/build/releases/agp-8-13-0-release-notes)
- [Kotlin 2.2.21 release](https://kotlinlang.org/docs/releases.html#release-details)
- [Compose compiler plugin](https://developer.android.com/develop/ui/compose/compiler)
- [Media3 releases](https://developer.android.com/jetpack/androidx/releases/media3)
- [Gradle distribution and wrapper checksums](https://gradle.org/release-checksums/)
- [Android emulator runner and KVM setup](https://github.com/ReactiveCircus/android-emulator-runner)
