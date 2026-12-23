#if os(macOS)
import AppKit
import AVKit
import SwiftUI

@MainActor
final class MacVideoPresentation: NSObject, NSWindowDelegate {
    enum Mode { case fullscreen, floating }

    private weak var inline: NSView?
    private var video: NSView?
    private var window: VideoPresentationWindow?
    private var mode: Mode?
    private var floatingFrame: NSRect?
    private weak var hiddenOwner: NSWindow?
    private weak var hiddenSheet: NSWindow?
    private var returnToFullscreen = false
    private var videoAspect: CGFloat = 16.0 / 9.0

    func updateVideoSize(_ size: CGSize) {
        guard size.width.isFinite, size.height.isFinite, size.width > 0, size.height > 0 else { return }
        let aspect = size.width / size.height
        guard aspect > 0, abs(aspect - videoAspect) > 0.001 else { return }
        videoAspect = aspect
        if mode == .floating, let window, let area = window.screen?.visibleFrame {
            fit(window, in: area, preferred: window.frame)
        }
    }

    private func fit(_ window: NSWindow, in area: NSRect, preferred: NSRect?) {
        let chrome = window.frame.height - window.contentRect(forFrameRect: window.frame).height
        let maxWidth = max(1, area.width - 24)
        let maxHeight = max(1, area.height - chrome - 24)
        let width = min(preferred?.width ?? 540, maxWidth, maxHeight * videoAspect)
        let size = NSSize(width: width, height: width / videoAspect)
        var frame = window.frameRect(forContentRect: NSRect(origin: .zero, size: size))
        frame.origin.x = max(area.minX, min(area.maxX - frame.width, (preferred?.maxX ?? area.maxX - 24) - frame.width))
        frame.origin.y = max(area.minY, min(area.maxY - frame.height, (preferred?.maxY ?? area.maxY - 24) - frame.height))
        window.contentAspectRatio = size
        window.setFrame(frame, display: true)
    }
    private var keepOnTop = true
    private var togglePlayback: (() -> Void)?

    func attach(_ video: NSView, to inline: NSView, togglePlayback: @escaping () -> Void) {
        self.video?.removeFromSuperview()
        self.video = video
        self.inline = inline
        self.togglePlayback = togglePlayback
        if let surface = window?.contentView?.subviews.first { mount(in: surface) }
        else { mount(in: inline) }
    }

    func detach(from inline: NSView) {
        guard self.inline === inline else { return }
        video?.removeFromSuperview()
        video = nil
        self.inline = nil
        togglePlayback = nil
    }

    func show(_ requested: Mode, title: String) {
        guard let inline, video != nil else { return }
        if mode == requested, let window {
            window.makeKeyAndOrderFront(nil)
            return
        }
        let screen = window?.screen ?? inline.window?.screen ?? NSScreen.main
        guard let screen else { return }
        let fromFullscreen = mode == .fullscreen
        returnToFullscreen = false
        window?.close()
        returnToFullscreen = requested == .floating && fromFullscreen
        let workArea = screen.visibleFrame
        let size = NSSize(width: min(540, workArea.width), height: min(330, workArea.height))
        let initial = NSRect(x: workArea.maxX - size.width - 24, y: workArea.maxY - size.height - 24,
                             width: size.width, height: size.height)
        let frame = requested == .fullscreen ? screen.frame :
            floatingFrame.flatMap { workArea.contains($0) ? $0 : nil } ?? initial
        let style: NSWindow.StyleMask = requested == .fullscreen ? .borderless : [.borderless, .resizable]
        let window = VideoPresentationWindow(contentRect: .zero, styleMask: style, backing: .buffered, defer: false)
        window.setFrame(frame, display: false)
        window.title = title
        window.backgroundColor = .black
        window.isReleasedWhenClosed = false
        window.delegate = self
        window.isMovable = requested == .floating
        window.isMovableByWindowBackground = requested == .floating
        window.collectionBehavior = requested == .floating ? [.canJoinAllSpaces, .fullScreenAuxiliary] : [.moveToActiveSpace, .fullScreenAuxiliary]
        window.level = requested == .fullscreen ? .init(rawValue: NSWindow.Level.mainMenu.rawValue + 1) :
            keepOnTop ? .floating : .normal
        window.minSize = NSSize(width: 260, height: 165)
        window.togglePlayback = { [weak self] in self?.togglePlayback?() }

        let root = NSView()
        let surface = NSView()
        root.addSubview(surface)
        surface.translatesAutoresizingMaskIntoConstraints = false
        NSLayoutConstraint.activate([
            surface.leadingAnchor.constraint(equalTo: root.leadingAnchor),
            surface.trailingAnchor.constraint(equalTo: root.trailingAnchor),
            surface.topAnchor.constraint(equalTo: root.topAnchor),
            surface.bottomAnchor.constraint(equalTo: root.bottomAnchor)
        ])
        window.contentView = root
        let controls = NSStackView()
        controls.orientation = .horizontal
        controls.spacing = 6
        controls.translatesAutoresizingMaskIntoConstraints = false
        root.addSubview(controls)
        if requested == .fullscreen {
            controls.addArrangedSubview(NSButton(title: "Picture in Picture", target: self, action: #selector(floatVideo)))
        } else {
            let pin = NSButton(checkboxWithTitle: "Pin", target: self, action: #selector(changePin(_:)))
            pin.toolTip = "Keep on Top"
            pin.state = keepOnTop ? .on : .off
            controls.addArrangedSubview(pin)
        }
        controls.addArrangedSubview(NSButton(title: "Play/Pause", target: self, action: #selector(playPause)))
        controls.addArrangedSubview(NSButton(title: requested == .fullscreen ? "Exit Fullscreen" : "Return",
                                            target: self, action: #selector(restoreVideo)))
        NSLayoutConstraint.activate([
            controls.topAnchor.constraint(equalTo: root.topAnchor, constant: 10),
            controls.trailingAnchor.constraint(equalTo: root.trailingAnchor, constant: -10)
        ])
        window.configureControls(controls)
        if requested == .floating { fit(window, in: workArea, preferred: floatingFrame) }
        self.window = window
        mode = requested
        mount(in: surface)
        if requested == .floating, let host = inline.window {
            // Hide only this presentation's original window, never unrelated app windows.
            let owner = host.sheetParent ?? host
            if owner.isVisible {
                hiddenOwner = owner
                if owner !== host { hiddenSheet = host }
                owner.orderOut(nil)
            }
        }
        window.makeKeyAndOrderFront(nil)
    }

    func end() {
        returnToFullscreen = false
        window?.close()
        restoreOwner()
        video?.removeFromSuperview()
        video = nil
        inline = nil
        togglePlayback = nil
    }

    func windowWillClose(_ notification: Notification) {
        guard let closing = notification.object as? VideoPresentationWindow, closing === window else { return }
        if mode == .floating { floatingFrame = closing.frame }
        closing.stopTrackingControls()
        mode = nil
        window = nil
        if let inline { mount(in: inline) }
        restoreOwner()
        if returnToFullscreen {
            returnToFullscreen = false
            show(.fullscreen, title: closing.title)
        }
    }

    private func restoreOwner() {
        guard let owner = hiddenOwner else { return }
        hiddenOwner = nil
        owner.makeKeyAndOrderFront(nil)
        if let sheet = hiddenSheet, sheet.sheetParent === owner { sheet.makeKeyAndOrderFront(nil) }
        hiddenSheet = nil
    }

    private func mount(in destination: NSView) {
        guard let video else { return }
        if let av = video as? AVPlayerView {
            av.controlsStyle = mode == .floating ? .floating : .inline
            av.videoGravity = .resizeAspect
        }
        video.removeFromSuperview()
        video.frame = destination.bounds
        video.autoresizingMask = [.width, .height]
        destination.addSubview(video)
    }

    @objc private func restoreVideo() { window?.close() }
    @objc private func playPause() { togglePlayback?() }
    @objc private func floatVideo() { show(.floating, title: window?.title ?? "Video") }

    @objc private func changePin(_ sender: NSButton) {
        keepOnTop = sender.state == .on
        window?.level = keepOnTop ? .floating : .normal
    }
}

private final class VideoPresentationWindow: NSWindow {
    var togglePlayback: (() -> Void)?
    private weak var fullscreenExit: NSView?
    private var hideExit: Task<Void, Never>?
    override var canBecomeKey: Bool { true }
    override var canBecomeMain: Bool { true }

    func configureControls(_ button: NSView) {
        fullscreenExit = button
        acceptsMouseMovedEvents = true
        revealFullscreenExit()
    }

    func stopTrackingControls() {
        hideExit?.cancel()
        hideExit = nil
        fullscreenExit = nil
    }

    private func revealFullscreenExit() {
        guard let button = fullscreenExit else { return }
        button.isHidden = false
        hideExit?.cancel()
        hideExit = Task { [weak button] in
            do { try await Task.sleep(for: .seconds(2)) } catch { return }
            button?.isHidden = true
        }
    }

    override func sendEvent(_ event: NSEvent) {
        if event.type == .mouseMoved || event.type == .leftMouseDragged ||
            event.type == .rightMouseDragged || event.type == .otherMouseDragged {
            revealFullscreenExit()
        }
        if event.type == .leftMouseDown && isMovableByWindowBackground,
           let root = contentView, let overlay = fullscreenExit,
           !overlay.frame.contains(event.locationInWindow),
           root.bounds.insetBy(dx: 8, dy: 8).contains(event.locationInWindow),
           event.locationInWindow.y > 54 {
            if event.clickCount == 2 { close() }
            else { performDrag(with: event) }
            return
        }
        super.sendEvent(event)
    }

    override func cancelOperation(_ sender: Any?) { close() }
    override func keyDown(with event: NSEvent) {
        switch event.keyCode {
        case 53: close()
        case 49: if !event.isARepeat { togglePlayback?() }
        default: super.keyDown(with: event)
        }
    }
}

struct MacVideoSurface<Drawable: NSView>: NSViewRepresentable {
    let presentation: MacVideoPresentation
    let make: () -> Drawable
    let release: (Drawable) -> Void
    let togglePlayback: () -> Void

    final class Coordinator {
        let presentation: MacVideoPresentation
        let release: (Drawable) -> Void
        var drawable: Drawable?

        init(presentation: MacVideoPresentation, release: @escaping (Drawable) -> Void) {
            self.presentation = presentation
            self.release = release
        }
    }

    func makeCoordinator() -> Coordinator { Coordinator(presentation: presentation, release: release) }

    func makeNSView(context: Context) -> NSView {
        let host = NSView()
        let drawable = make()
        context.coordinator.drawable = drawable
        presentation.attach(drawable, to: host, togglePlayback: togglePlayback)
        return host
    }

    func updateNSView(_ host: NSView, context: Context) {}

    static func dismantleNSView(_ host: NSView, coordinator: Coordinator) {
        coordinator.presentation.detach(from: host)
        if let drawable = coordinator.drawable { coordinator.release(drawable) }
        coordinator.drawable = nil
    }
}
#endif
