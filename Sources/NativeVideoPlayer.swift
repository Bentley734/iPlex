import SwiftUI
#if os(macOS)
import AppKit
import VLCKit
#elseif os(iOS)
import MobileVLCKit
#elseif os(tvOS)
import TVVLCKit
#endif

struct NativeVideoPlayer: View {
    let url: URL
    let startAt: Double
    let subtitleMode: VideoSubtitleMode
    let progress: (Double, Bool) -> Void
    let fallback: ((Double) -> Void)?
    var onFailure: (() -> Void)? = nil
    var streamReferer: URL? = nil
    var streamAudioLanguage: String? = nil
    var playbackState: ((Double, VideoWatchAction) -> Void)? = nil

    @Environment(\.accessibilityVoiceOverEnabled) private var voiceOver
    @State private var controlsVisible = true
    @State private var activity = 0
    #if os(tvOS)
    @FocusState private var revealFocused: Bool
    #endif

    #if os(macOS)
    @Environment(\.macVideoPresentation) private var presentation
    #endif
    @State private var player = VLCMediaPlayer(options: ["--quiet", "--no-interact"])
    @State private var current = 0.0
    @State private var duration = 0.0
    @State private var seekable = false
    @State private var playing = false
    @State private var ready = false
    @State private var ended = false
    @State private var scrubbing = false
    @State private var scrubPosition = 0.0
    @State private var subtitles: [SubtitleTrack] = []
    @State private var selectedSubtitle: Int32 = -1
    @State private var subtitleDefaultApplied = false
    @State private var subtitleCount = -1

    private struct SubtitleTrack: Identifiable, Equatable {
        let id: Int32
        let name: String
    }

    var body: some View {
        ZStack(alignment: .bottom) {
            drawable.frame(maxWidth: .infinity, maxHeight: .infinity)
                .overlay {
                    if !ready { ProgressView("Opening video…").allowsHitTesting(false) }
                }
                #if !os(tvOS)
                .contentShape(Rectangle())
                .onTapGesture { revealControls() }
                #endif
            if controlsVisible || !playing || scrubbing || voiceOver {
                controls.padding(.top, 10).background(Color.black.opacity(0.74))
                    .transition(.opacity)
                    #if os(tvOS)
                    .onMoveCommand { _ in revealControls() }
                    #endif
            }
            #if os(tvOS)
            if !controlsVisible && playing && !voiceOver {
                Button(action: revealControls) {
                    Color.clear.frame(maxWidth: .infinity, maxHeight: .infinity).contentShape(Rectangle())
                }
                .buttonStyle(.plain)
                .focusEffectDisabled()
                .focused($revealFocused)
                .task { revealFocused = true }
                .accessibilityLabel("Show playback controls")
                .onMoveCommand { _ in revealControls() }
            }
            #endif
        }
        .animation(.easeOut(duration: 0.16), value: controlsVisible)
        #if os(tvOS)
        .onPlayPauseCommand(perform: toggle)
        #elseif os(macOS)
        .onContinuousHover { phase in
            if case .active = phase { revealControls() }
        }
        #endif
        .onChange(of: playing) { _, _ in revealControls() }
        .onChange(of: scrubbing) { _, _ in revealControls() }
        .task(id: activity) {
            guard playing, !scrubbing, !voiceOver else { return }
            do { try await Task.sleep(for: .seconds(2)) } catch { return }
            controlsVisible = false
        }
        .task(id: url) { await play() }
        #if os(macOS)
        .onReceive(NotificationCenter.default.publisher(for: NSApplication.willTerminateNotification)) { _ in
            stopPlayback()
        }
        #endif
        .onDisappear(perform: stopPlayback)
    }

    private func stopPlayback() {
        guard player.media != nil else { return }
        if ready && !ended {
            if let playbackState { playbackState(current, .stopped) }
            else { progress(current, false) }
        }
        player.stop()
        player.media = nil
    }

    private func revealControls() {
        controlsVisible = true
        activity &+= 1
    }

    private var controls: some View {
        VStack(spacing: 8) {
            HStack(spacing: 14) {
                Button("Back 10 seconds", systemImage: "gobackward.10") { seek(current - 10) }
                    .labelStyle(.iconOnly).disabled(!seekable)
                Button(playing ? "Pause" : "Play", systemImage: playing ? "pause.fill" : "play.fill", action: toggle)
                    .labelStyle(.iconOnly).disabled(!ready)
                Button("Forward 10 seconds", systemImage: "goforward.10") { seek(current + 10) }
                    .labelStyle(.iconOnly).disabled(!seekable)
                Text(time(current)).monospacedDigit()
                #if os(tvOS)
                ProgressView(value: min(current, duration), total: max(duration, 1))
                #else
                Slider(value: Binding(get: { scrubbing ? scrubPosition : min(current, max(duration, 1)) },
                                      set: { scrubPosition = $0; if !scrubbing { seek($0) } }),
                       in: 0...max(duration, 1)) { Text("Playback position") }
                onEditingChanged: { editing in
                    if editing { scrubPosition = current }
                    else { seek(scrubPosition) }
                    scrubbing = editing
                }.disabled(!seekable || duration <= 0)
                #endif
                Text(time(duration)).monospacedDigit()
            }
            .font(.callout)
            .padding(.horizontal, 16).padding(.bottom, 10)
            HStack {
                if !subtitles.isEmpty {
                    Picker("Subtitles", selection: Binding(
                        get: { selectedSubtitle },
                        set: { player.currentVideoSubTitleIndex = $0; selectedSubtitle = $0 }
                    )) {
                        Text("Off").tag(Int32(-1))
                        ForEach(subtitles) { Text($0.name).tag($0.id) }
                    }
                }
                if let fallback { Button("Use Compatibility Mode") { fallback(current) } }
            }
            .font(.callout).padding(.horizontal, 16).padding(.bottom, 8)
        }
    }

    @ViewBuilder private var drawable: some View {
        #if os(macOS)
        if let presentation {
            MacVideoSurface<VLCVideoView>(presentation: presentation, make: {
                let view = VLCVideoView()
                player.drawable = view
                return view
            }, release: { view in
                if player.drawable as? NSView === view { player.drawable = nil }
            }, togglePlayback: toggle)
        }
        #else
        VideoDrawable(player: player)
        #endif
    }

    private func makeMedia() -> VLCMedia {
        let media = VLCMedia(url: url)
        if !url.isFileURL, streamAudioLanguage != nil { media.addOption(":network-caching=15000") }
        if let streamReferer, ["https", "http"].contains(streamReferer.scheme?.lowercased() ?? "") {
            media.addOption(":http-referrer=" + streamReferer.absoluteString)
        }
        if let language = streamAudioLanguage, language != "all", !language.isEmpty {
            media.addOption(":audio-language=" + language)
        }
        return media
    }

    private func play() async {
        player.media = makeMedia()
        player.play()
        let start = ContinuousClock.now
        var lastReport = start
        var awaitingSeek = startAt >= 5
        while !Task.isCancelled {
            let elapsed = Double(player.time.value?.intValue ?? 0) / 1_000
            playing = player.isPlaying
            if playing || (elapsed > 0 && player.hasVideoOut) { ready = true }
            switch player.state {
            case .playing, .paused: ready = true
            case .ended:
                if !ended {
                    ended = true
                    #if os(macOS)
                    presentation?.returnInline()
                    #endif
                    progress(current, true)
                }
            case .error:
                playbackFailed()
                return
            default: break
            }
            if elapsed > 0 || (!ended && ready) { current = max(0, elapsed) }
            let length = Double(player.media?.length.value?.intValue ?? 0) / 1_000
            if length > 0 { duration = length }
            seekable = player.isSeekable
            if ready && !ended { updateSubtitles() }
            #if os(macOS)
            if ready && player.hasVideoOut { presentation?.updateVideoSize(player.videoSize) }
            #endif
            if awaitingSeek, ready, seekable, duration > 0 {
                awaitingSeek = false
                if startAt < duration { seek(startAt) }
            }
            if ready, playing, !awaitingSeek, !ended, ContinuousClock.now - lastReport >= .seconds(5) {
                lastReport = ContinuousClock.now
                progress(current, false)
            }
            if !ready && ContinuousClock.now - start > .seconds(30) {
                playbackFailed()
                return
            }
            do { try await Task.sleep(for: .milliseconds(250)) }
            catch { return }
        }
    }

    private func playbackFailed() {
        #if os(macOS)
        presentation?.returnInline()
        #endif
        if let fallback { fallback(current) } else { onFailure?() }
    }

    private func toggle() {
        guard ready else { return }
        revealControls()
        if playing {
            player.pause()
            playbackState?(current, .paused)
        }
        else {
            if ended {
                player.media = makeMedia()
                ended = false
                current = 0
                subtitleDefaultApplied = false
                subtitleCount = -1
            }
            player.play()
        }
    }

    private func updateSubtitles() {
        let count = Int(player.numberOfSubtitlesTracks)
        if count != subtitleCount {
            subtitleCount = count
            let ids = player.videoSubTitlesIndexes as? [NSNumber] ?? []
            let names = player.videoSubTitlesNames as? [String] ?? []
            subtitles = ids.enumerated().compactMap { index, number in
                guard number.int32Value >= 0 else { return nil }
                let name = names.indices.contains(index) ? names[index] : "Track \(index + 1)"
                return SubtitleTrack(id: number.int32Value, name: name)
            }
        }
        if !subtitleDefaultApplied, !subtitles.isEmpty {
            if subtitleMode == .off { player.currentVideoSubTitleIndex = -1 }
            subtitleDefaultApplied = true
        }
        let track = player.currentVideoSubTitleIndex
        selectedSubtitle = subtitles.contains { $0.id == track } ? track : -1
    }

    private func seek(_ seconds: Double) {
        guard seekable else { return }
        revealControls()
        current = min(max(0, seconds), max(duration, 0))
        player.time = VLCTime(int: Int32(clamping: Int(current * 1_000)))
        if !playing { playbackState?(current, .paused) }
    }

    private func time(_ seconds: Double) -> String {
        let total = Int(max(seconds, 0))
        if total >= 3_600 { return String(format: "%d:%02d:%02d", total / 3_600, (total / 60) % 60, total % 60) }
        return String(format: "%d:%02d", total / 60, total % 60)
    }
}

#if os(macOS)
extension EnvironmentValues {
    @Entry var macVideoPresentation: MacVideoPresentation?
}
#else
private struct VideoDrawable: UIViewRepresentable {
    let player: VLCMediaPlayer

    func makeUIView(context: Context) -> UIView {
        let view = UIView()
        view.backgroundColor = .black
        player.drawable = view
        return view
    }

    func updateUIView(_ view: UIView, context: Context) {}

    func makeCoordinator() -> VLCMediaPlayer { player }

    static func dismantleUIView(_ view: UIView, coordinator: VLCMediaPlayer) {
        if coordinator.drawable as? UIView === view { coordinator.drawable = nil }
    }
}
#endif
