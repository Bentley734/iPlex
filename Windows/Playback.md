# iPlex playback on Windows

## Resume playback

Open Movies or TV Shows to find Continue Watching. Select a card to resume, or open a title’s details to play it from the beginning. Hover over a card or focus it with Tab to reveal the remove button.

iPlex reads playback positions from the selected Plex server and sends progress every five seconds during playback, as well as on pause, seek, stop and completion. Other players must use the same Plex account and server. The server applies its own rules for minimum progress and completion. Removing a card uses Plex’s Remove from Continue Watching action. Mark Watched and Mark Unwatched remain separate commands.

The app saves a local copy and queues changes while offline. When the server reconnects, a newer server viewing takes precedence over a queued change. New downloads retain their Plex identity. Older downloads without an identity keep local positions only.

Music, Downloads and Tool Drive have separate Continue Listening shelves. These positions stay on this Windows profile. A playlist resumes the same track occurrence after reordering. To remove an entry, hover or focus the card and select ×. This leaves the source media in place.

## iStream

Open iStream below Downloads in the sidebar to browse Movies, TV Shows and Anime. Search or choose a category, then select a title and, for shows, an episode. Use Add to Watchlist to save it. Available streams depend on the selected sources. Choose one to play in iPlex or use Download when offered.

In iStream Settings, choose sources and add-ons, set your preferred audio language, or enable automatic playback of the highest quality matching source. Plex Library uses the account, server and video libraries selected in iPlex. Matching versions from that server appear first, including for anime. When autoplay is enabled, iStream tries the highest quality Plex match before other sources. Some entries, including KotoPlay, open the provider’s website. Availability can change.

Playing a linked Plex source also reads and reports your position to Plex. iStream’s own Watchlist, Continue Watching, Downloads and preferences are local to `%LOCALAPPDATA%\Music Room\iStream`. This section starts with an empty library. It leaves the standalone iStream app’s profile and the main iPlex libraries untouched.

Playback waits for up to 16 MiB of a regular video file or about 25 seconds of a supported on-demand HLS stream. While the video plays, iStream continues downloading into temporary storage, even when paused. Seeking takes priority over downloading later sections. Closing the video stops the download and clears the temporary files. Choose Download to keep a permanent copy.

Live streams, unsupported playlists and sources without enough temporary storage use the player’s network buffer. A slow source may still stall.

The Windows integration is based on [iStream 0.2.15](https://github.com/Bentley734/iStream/tree/ffd5c2c). It uses iPlex’s native video player and bundled decoders.

## Player controls

The native player opens inside iPlex. Move the pointer or press a key to bring back the controls after two seconds of inactivity. Use the captions button for subtitles. For Plex videos the ellipsis menu contains Compatibility Mode and any available versions. For iStream it lists the audio tracks.

| Key | Action |
| --- | --- |
| Space | Play or pause |
| Left or Right | Skip ten seconds |
| Up or Down | Adjust volume |
| M | Mute or restore sound |
| F | Toggle fullscreen |
| P | Toggle Picture in Picture |
| Escape | Return from fullscreen or PiP, or close inline video |

PiP hides the main iPlex window until you return to the player or close the video. It opens at the video’s display aspect ratio and stays above other windows. Drag the picture to move it and drag any edge or corner to resize it. Reopening PiP fits the picture again while retaining your preferred size and position where space permits. Use Return to player to continue in the main window. Compatibility playback uses the app window for PiP.

Settings shares the equalizer between Music and Tool Drive. Movies, TV and iStream use independent audio outputs. The bundled decoders handle additional formats without installing a system codec pack. Some music formats must download and decode into the local playback cache before starting. The cache limits each input and decoded file to about 2 GiB. Formats, profiles, hardware and Plex server settings can affect playback.

## Appearance

Select the sidebar icon at the lower left to show or hide navigation. The previous width returns when you reopen it.

Under **Settings → Liquid Glass → Wallpaper**, select **Choose Image…** to import a local image up to 25 MB. The app stores a resized copy in the Windows profile. Select a thumbnail to switch backgrounds, adjust Dimming, or choose Remove Custom Image. The OLED theme keeps a black background and retains the saved wallpaper for Liquid Glass.

## Windows verification

Build with `scripts/build-windows-release.ps1` in Windows PowerShell 5.1. In addition to the pinned iPlex playback archive, the build verifies the VideoLAN.LibVLC.Windows 3.0.24 package and extracts its matching transcode and smem plugins for x86, x64 and ARM64. Both inputs can be cached in `build/upstream`.

Run from the repository root after building. The integration checks use synthetic fixtures and mock Plex requests.

```powershell
node --test Windows/Tests/MusicContinue.test.cjs Windows/Tests/ToolDriveContinue.test.cjs Windows/Tests/VideoContinue.test.cjs
powershell.exe -NoProfile -File Windows/Tests/run-istream-checks.ps1
powershell.exe -NoProfile -File Windows/Tests/run-buffer-checks.ps1
powershell.exe -NoProfile -File Windows/Tests/run-buffer-player-checks.ps1 -FFmpegPath "C:\path\to\ffmpeg.exe"
powershell.exe -NoProfile -File Windows/Tests/run-video-checks.ps1
powershell.exe -NoProfile -File Windows/Tests/run-video-sync-checks.ps1
powershell.exe -NoProfile -File Windows/Tests/ToolDriveAudioChecks.ps1 -AppPath dist/iPlex.exe
powershell.exe -NoProfile -File Windows/Tests/run-codec-checks.ps1 -FFmpegPath "C:\path\to\ffmpeg.exe"
```

FFmpeg generates the test media. End users do not need to install it.
