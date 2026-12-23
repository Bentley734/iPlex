# iPlex

iPlex is an independent music and video player for Plex libraries on macOS, Windows, iPhone, iPad, and Apple TV.

Browse artists, albums, genres, tracks, and playlists with Plex artwork and metadata. Choose which sections appear in Settings. Open **Header Logos & Wordmarks** to browse logo and wordmark previews for each section, then choose **Apply** to use your selection. All platforms use the Prismatic Note Dark app icon. Liquid Glass has independent text and accent colors, plus adjustable tint and transparency. The Classic iPod and iPod Video mini-player layouts include click-wheel controls. Settings include an equalizer and **Cache Library Artwork**, which downloads album covers, artist pictures, and movie and TV show posters from the selected Plex libraries.

Movies and TV each remember their own Plex library selection. Browse movie posters and TV seasons, then select a movie or episode to play it. iPlex can play MKV and WebM locally through its bundled VideoLAN engine. The app also supports Direct Play through each platform’s media decoder. If the device cannot play that version, iPlex requests a compatible stream from Plex Media Server. You can also choose **Use Compatibility Mode** during playback. Fullscreen is available during playback. On macOS and Windows, Picture in Picture hides the library and fits the video into a borderless window. Drag the picture to move it or drag an edge to resize it. Returning to the player or stopping playback brings the main window back. On iPhone, iPad, and compatible Apple TV hardware, the system player provides Picture in Picture for supported streams. Direct Play depends on the device, file container, and codecs. Compatibility mode requires video transcoding on the Plex server.

Choose **Settings → Theme → Liquid Glass OLED** for pure black backgrounds and darker glass on every platform, including players and Tool Drive. Text and accent colors remain customizable. Background images, gradients, tint, transparency, and artwork motion settings are saved and return when you switch back to **Liquid Glass**.

## iStream and playback history

Choose **iStream** directly below **Downloads** to browse movies, TV shows and anime. When a title or episode matches your linked Plex libraries, iStream lists those sources first. Change the linked account, server or libraries in iPlex Settings. Other sources and available download formats vary by platform.

**Continue Watching** uses the selected Plex server for linked videos. Use the same account and server on each device. Music and Tool Drive resume positions, external stream history, and saved downloads stay on the device.

Windows preloads supported iStream videos and continues fetching while you watch. This can use the full size of a movie in temporary storage and network data. See the [Windows playback guide](Windows/Playback.md) for controls and buffering details. The [Android preview](Android/README.md) has its own playback and storage limits.

## Install

Download the build for your platform from [GitHub Releases](https://github.com/Bentley734/iPlex/releases).

An Android phone and tablet preview is also available as a separate [development build](Android/README.md). Android builds are tested independently while the stable release workflow continues to publish the four existing platforms together.

To connect your Plex account, choose **Connect Plex** in iPlex. Go to [plex.tv/link](https://plex.tv/link) on your phone or computer and enter the four-character code shown in iPlex. The app connects automatically after approval. If the code expires, choose **Connect Plex** again to get a new one.

- **macOS 14 or later** — Unzip the macOS download and move iPlex to Applications. The build is ad hoc signed.
- **Windows** — Extract the Windows ZIP and open iPlex.exe. The Microsoft Edge WebView2 Runtime is required.
- **iOS 17 and tvOS 17 or later** — The IPA downloads are unsigned and require signing before installation.

## Build

- **macOS** — Run `./build.sh` with Xcode or Apple's Command Line Tools. The universal app is written to `dist/iPlex.app`.
- **iOS and tvOS** — Run `./fetch-video-dependencies.sh apple`, then open `MusicRoom.xcodeproj` in Xcode and select the `MusicRoom-iOS` or `MusicRoom-tvOS` scheme. Configure signing for your device. The checked-in project can be regenerated from `project.yml` with XcodeGen.
- **Windows** — On macOS, run `./fetch-video-dependencies.sh windows` and `python3 Windows/build.py --help`. The build takes a C# compiler, .NET Framework 4.8 reference assemblies, the [WebView2 SDK 1.0.3537.50](https://www.nuget.org/packages/Microsoft.Web.WebView2/1.0.3537.50), and the decoder binaries built with `Windows/Codecs/build-decoders.sh`. Build dependencies and license details for the decoders are in [Windows/Codecs/ThirdParty.txt](Windows/Codecs/ThirdParty.txt).

See [Windows playback and appearance](Windows/Playback.md) for Plex sync, local listening history, player shortcuts, PiP, wallpapers and test instructions.

On Windows, use Windows PowerShell 5.1 with Python 3 on PATH. The build reuses the verified v0.1.57 playback runtimes and adds matching audio plugins from the checksum-pinned VideoLAN.LibVLC.Windows 3.0.24 package.

```powershell
powershell.exe -NoProfile -File Windows\build-from-release.ps1 -UpstreamArchive "C:\path\to\v0.1.57\iPlex.Windows.zip"
```

The script verifies the upstream archive's SHA-256, compiles the current C# and Web UI with the fixed dark icon, and writes the EXE, Windows ZIP, and build provenance to `dist`. Run `powershell.exe -NoProfile -File Windows\Tests\run-pin-checks.ps1` for the offline linking checks.

The Windows player bundles [hls.js 1.7.4 Light](https://github.com/video-dev/hls.js/tree/v1.7.4) for the Plex compatibility stream. Its license is included in the Windows download.

## Releases

Push a stable version tag to run **Release all platforms** automatically:

```shell
git tag v0.1.59
git push origin v0.1.59
```

The workflow builds Windows, universal macOS, iOS, and Apple TV from the same immutable commit. It derives application version metadata from the tag and gives all Apple packages the same advancing build number. Version files do not need a separate manual bump for this workflow.

All four builds and package checks must pass before publication starts. The publisher verifies versions, source revisions, archives, and SHA-256 checksums, uploads every package to a draft release, verifies GitHub's uploaded digests, then publishes the complete release as latest. A failed platform leaves the release unpublished. Existing published downloads are never overwritten.

For a test build, open **Actions → Release all platforms → Run workflow**, enter the intended version tag and source branch, and leave **Publish after all builds pass** unchecked. The dry run builds all four packages and saves a `complete-release` artifact without changing GitHub releases or tags. Check that option to publish from the manual workflow; an existing tag always selects its own commit, and a new tag is created for the selected source when publication completes.

Use normal Git credentials to push one release tag at a time, or start the manual workflow. GitHub does not trigger tag-push workflows for tags created with a workflow's own `GITHUB_TOKEN`. Build artifacts are retained for 14 days, and failed jobs can be rerun. If uploaded draft assets differ from a rebuilt package, the publisher stops for inspection instead of replacing them.

macOS releases remain ad hoc signed. iOS and Apple TV releases remain unsigned IPAs requiring signing before installation. The workflow does not require Apple signing credentials.

The packages ship dynamically linked VideoLAN playback libraries. See [the license](Assets/VideoLAN-LICENSE.txt) and [the matching upstream source and build information](Assets/VideoLAN-SOURCE.txt).
