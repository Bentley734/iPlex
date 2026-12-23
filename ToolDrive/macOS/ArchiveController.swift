import AppKit
import WebKit

struct CatalogSourceContext {
    let showID: Int
    let sourceID: Int
    let date: String
    let venue: String
    let city: String
    let versionLabel: String
    let version: Int
    let allowsUnversionedPlexAlbum: Bool
    let hasAmbiguousPlexVersion: Bool

    var displayContext: String {
        [date, venue, versionLabel].filter { !$0.isEmpty }.joined(separator: " · ")
    }

    var archiveRecording: ArchiveRecording {
        ArchiveRecording(sourceID: sourceID, showID: showID, date: date, version: version)
    }

    var libraryDescriptor: LibrarySourceDescriptor {
        LibrarySourceDescriptor(sourceID: sourceID, showID: String(showID), date: date,
                                venue: venue, version: versionLabel)
    }
}

final class AppDelegate: NSObject, WKScriptMessageHandler, WKNavigationDelegate {
    var activeCatalog = [String: Any]()
    var catalogOperation: UpdateOperation?
    var cacheNotice = "Bundled catalog · available offline"
    let content = NSView()
    var window: NSWindow! { content.window }
    var pauseOutsidePlayback: (() -> Void)?
    weak var transport: ToolDriveTransport?
    var openPlexSettings: (() -> Void)?

    func setPlaybackVolume(_ value: Double) { playerController.setPlaybackVolume(value) }
    func setPlaybackEqualizer(_ settings: PlaybackEQSettings) { playerController.setEqualizer(settings) }
    func setPlaybackVisualizer(_ active: Bool) { playerController.setVisualizerActive(active) }
    var web: WKWebView!
    private var iplexAppearance: NSDictionary?
    private var catalogActive = false
    private var checkedCatalogOnOpen = false

    func setIPlexAppearance(_ appearance: [String: Any]) {
        guard iplexAppearance != appearance as NSDictionary else { return }
        iplexAppearance = appearance as NSDictionary
        let oled = appearance["oled"] as? Bool == true
        content.wantsLayer = true
        content.layer?.backgroundColor = (oled ? NSColor.black : NSColor.clear).cgColor
        web?.underPageBackgroundColor = oled ? .black : .clear
        publishIPlexAppearance()
    }

    private func publishIPlexAppearance() {
        guard let iplexAppearance else { return }
        web?.evaluateJavaScript("window.applyIPlexArchiveAppearance?.(\(javascriptJSON(iplexAppearance)))", completionHandler: nil)
    }
    var glassView: NSView?
    var glassMenuItem: NSMenuItem?
    var restoreGlassMenuFocus = false
    let glassWallpapers = GlassWallpaperPreferences(defaults: .standard, wallpaperIDs: GlassWallpaper.choices.map(\.id))
    let liveLinkService = LiveMediaService()
    let playerMediaService = LiveMediaService()
    private let compareRequests = RecordingTrackRequests()
    private let comparisonPreview = RecordingPreview()
    private var comparisonManifests = [ArchiveRecording: [LiveTrack]]()
    private var comparisonSession: Int?
    private var comparisonPlaying: Int?
    private let albumRequests = RecordingTrackRequests()
    private var albumOperation: UpdateOperation?
    private var resumingAlbum = false
    private var albumSelection: (album: LiveAlbum, tracklist: LiveAlbumTracklist, session: Int)?
    lazy var playerController = PlayerController(media: playerMediaService)
    lazy var plexService = PlexService(
        version: Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "1.0"
    )
    var libraryController: LibraryController?
    var liveDownloadLinks = LiveMediaService.DownloadLinks()
    var downloadResolvers = [Int: LiveMediaService]()
    var downloadBrowsers = [Int: AnyObject]()
    private let listening = ArchiveListening()
    var playerTracks = [[String: Any]]()
    var lastPlayerState = [String: Any]()
    var playerContextLabel = ""
    var playerClosed = true
    var playerUsesPlex = false
    var plexServers = [PlexServer]()
    var plexLibraries = [PlexLibrary]()
    var plexLoadingLibraries = false
    var plexLibraryMessage = ""
    var plexLibraryGeneration = 0
    var plexMatches = [String: PlexSearchResult]()
    var plexMatchOrder = [String]()
    var plexSearching = false
    var plexAutoplaySearch = false
    var plexSearchGeneration = 0
    var plexAuthorizationGeneration = 0
    var plexAuthorizationDeadline = Date.distantPast
    let testing = false
    var dataURL: URL {
        if let path = ProcessInfo.processInfo.environment["TOOL_DRIVE_DATA_DIR"] { return URL(fileURLWithPath: path, isDirectory: true) }
        return FileManager.default.urls(for: .applicationSupportDirectory, in: .userDomainMask)[0].appendingPathComponent("iPlex/Tool Drive", isDirectory: true)
    }
    var savedURL: URL { dataURL.appendingPathComponent("saved-shows.json") }
    var customBackgroundURL: URL { dataURL.appendingPathComponent("custom-background.jpg") }
    private var importingCustomBackground = false

    private func customBackgroundDataURL() -> String {
        guard let bytes = try? CustomBackground.read(customBackgroundURL),
              !bytes.isEmpty, bytes.count <= CustomBackground.maximumOutputBytes else { return "" }
        return "data:image/jpeg;base64," + bytes.base64EncodedString()
    }
    func start() {
        guard web == nil else { return }
        let config = WKWebViewConfiguration()
        config.websiteDataStore = .nonPersistent()
        // Let the iPlex glass surface show through WebKit's transparent document.
        if config.responds(to: NSSelectorFromString("_setDrawsBackground:")) {
            config.setValue(false, forKey: "drawsBackground")
        }
        let controller = config.userContentController
        if let iplexAppearance {
            controller.addUserScript(WKUserScript(source: "window.initialIPlexArchiveAppearance = \(javascriptJSON(iplexAppearance))",
                                                 injectionTime: .atDocumentStart, forMainFrameOnly: true))
        }
        controller.add(self, name: "savedShows")
        controller.add(self, name: "listenedShows")
        controller.add(self, name: "updates")
        controller.add(self, name: "theme")
        controller.add(self, name: "picture")
        controller.add(self, name: "logo")
        controller.add(self, name: "topBarLogo")
        controller.add(self, name: "appIconPicker")
        controller.add(self, name: "customBackground")
        controller.add(self, name: "homePreferences")
        controller.add(self, name: "resumeShow")
        controller.add(self, name: "liquidGlass")
        controller.add(self, name: "glassChrome")
        controller.add(self, name: "wallpaper")
        controller.add(self, name: "glassStyle")
        controller.add(self, name: "tracklistPosition")
        controller.add(self, name: "visualizer")
        controller.add(self, name: "equalizer")
        controller.add(self, name: "live")
        controller.add(self, name: "player")
        controller.add(self, name: "download")
        controller.add(self, name: "library")
        controller.add(self, name: "plex")
        let bundled = try! Data(contentsOf: ArchiveResources.url("catalog", "json")!)
        activeCatalog = try! JSONSerialization.jsonObject(with: bundled) as! [String: Any]
        try! CatalogUpdate.retainOnDriveShows(in: &activeCatalog)
        let cachedURL = dataURL.appendingPathComponent("catalog-update.json")
        if FileManager.default.fileExists(atPath: cachedURL.path) {
            do {
                let cache = try CatalogUpdate.readCache(at: cachedURL, relativeTo: activeCatalog)
                activeCatalog = cache.catalog
                cacheNotice = "Last checked " + (cache.checkedAt ?? "previously")
            } catch { cacheNotice = "Saved catalog unreadable. Using the bundled snapshot." }
        }
        var saved = "[]"
        var storageWarning = false
        if FileManager.default.fileExists(atPath: savedURL.path) {
            do {
                let data = try Data(contentsOf: savedURL)
                guard let values = try JSONSerialization.jsonObject(with: data) as? [String] else { throw CocoaError(.fileReadCorruptFile) }
                saved = String(data: try JSONSerialization.data(withJSONObject: values), encoding: .utf8)!
            } catch { storageWarning = true }
        }
        let encoded = String(data: try! JSONSerialization.data(withJSONObject: [saved]), encoding: .utf8)!
        let theme = catalogThemes.effectiveTheme
        catalogThemes.select(theme)
        if exclusiveGlassActive { glassWallpapers.enterTheme() }
        let picture = UserDefaults.standard.string(forKey: "frontRowPicture") ?? "blue-silhouette"
        let logo = UserDefaults.standard.string(forKey: "catalogLogo") ?? "classic"
        let topBarLogo = UserDefaults.standard.string(forKey: "catalogTopBarLogo") ?? logo
        let tracklistPosition = UserDefaults.standard.string(forKey: "tracklistPosition") ?? "bottom"
        let visualizerPreset = UserDefaults.standard.string(forKey: "visualizerPreset") ?? "mirroredStage"
        controller.addUserScript(WKUserScript(source: """
        (() => {
          let saved = (\(encoded))[0];
          window.toolMac = {
            theme: (\(javascriptJSON([theme])))[0],
            lastStandardTheme: (\(javascriptJSON([catalogThemes.lastStandardTheme])))[0],
            setTheme: id => window.webkit.messageHandlers.theme.postMessage(id),
            picture: (\(javascriptJSON([picture])))[0],
            setPicture: id => window.webkit.messageHandlers.picture.postMessage(id),
            wallpaper: (\(javascriptJSON([glassWallpapers.wallpaper])))[0],
            wallpaperChoice: (\(javascriptJSON([glassWallpapers.choice])))[0],
            glassAccent: (\(javascriptJSON([catalogThemes.glassAccent])))[0],
            glassOpacity: \(catalogThemes.glassOpacity),
            setGlassStyle: (accent, opacity) => window.webkit.messageHandlers.glassStyle.postMessage(JSON.stringify({accent, opacity})),
            setWallpaper: id => window.webkit.messageHandlers.wallpaper.postMessage(id),
            logo: (\(javascriptJSON([logo])))[0],
            setLogo: id => window.webkit.messageHandlers.logo.postMessage(id),
            topBarLogo: (\(javascriptJSON([topBarLogo])))[0],
            setTopBarLogo: id => window.webkit.messageHandlers.topBarLogo.postMessage(id),
            openAppIconPicker: () => window.webkit.messageHandlers.appIconPicker.postMessage("open"),
            customBackground: (\(javascriptJSON([customBackgroundDataURL()])))[0],
            homePreferences: \(javascriptJSON(testing ? [:] : UserDefaults.standard.dictionary(forKey: "homePreferences") ?? [:])),
            saveHomePreferences: value => window.webkit.messageHandlers.homePreferences.postMessage(JSON.stringify(value)),
            chooseCustomBackground: () => window.webkit.messageHandlers.customBackground.postMessage("choose"),
            removeCustomBackground: () => window.webkit.messageHandlers.customBackground.postMessage("remove"),
            listenedShows: \(javascriptJSON(testing ? [] : UserDefaults.standard.stringArray(forKey: "listenedConcertIDs") ?? [])),
            saveListenedShows: ids => window.webkit.messageHandlers.listenedShows.postMessage(JSON.stringify(ids)),
            listening: value => window.webkit.messageHandlers.resumeShow.postMessage(JSON.stringify(value)),
            liquidGlassAvailable: true,
            nativeGlassToolbar: \(supportsNativeGlassToolbar),
            liquidGlassEnabled: \(liquidGlassEnabled),
            setLiquidGlass: enabled => window.webkit.messageHandlers.liquidGlass.postMessage(enabled ? 'on' : 'off'),
            glassChrome: state => window.webkit.messageHandlers.glassChrome.postMessage(JSON.stringify(state)),
            tracklistPosition: (\(javascriptJSON([tracklistPosition])))[0],
            setTracklistPosition: id => window.webkit.messageHandlers.tracklistPosition.postMessage(id),
            visualizerPreset: (\(javascriptJSON([visualizerPreset])))[0],
            visualizer: value => window.webkit.messageHandlers.visualizer.postMessage(JSON.stringify(value)),
            equalizer: value => window.webkit.messageHandlers.equalizer.postMessage(JSON.stringify(value)),
            catalog: \(javascriptJSON(activeCatalog)),
            load: () => saved,
            save: value => { saved = value; window.webkit.messageHandlers.savedShows.postMessage(value); },
            live: value => window.webkit.messageHandlers.live.postMessage(JSON.stringify(value)),
            player: value => window.webkit.messageHandlers.player.postMessage(JSON.stringify(value)),
            download: value => window.webkit.messageHandlers.download.postMessage(JSON.stringify(value)),
            library: value => window.webkit.messageHandlers.library.postMessage(JSON.stringify(value)),
            plex: value => window.webkit.messageHandlers.plex.postMessage(JSON.stringify(value))
          };
        })();
        """, injectionTime: .atDocumentStart, forMainFrameOnly: true))
        web = WKWebView(frame: .zero, configuration: config)
        web.navigationDelegate = self
        web.underPageBackgroundColor = iplexAppearance?["oled"] as? Bool == true ? .black : .clear
        installCatalogContent()
        do {
            libraryController = try LibraryController(baseURL: dataURL.appendingPathComponent("Library", isDirectory: true))
        } catch {
            DispatchQueue.main.async { self.alert("Library unavailable", "The catalog and streaming player still work, but the offline Library could not be opened. \(error.localizedDescription)") }
        }
        configurePlayerCallbacks()
        if !testing { configurePlexCallbacks() }
        loadCatalogPage()
        if storageWarning {
            DispatchQueue.main.async { self.alert("Saved shows could not be read", "The catalog is still available. Your saved-shows file has not been changed.") }
        }
    }
    func loadCatalogPage() {
        guard let html = ArchiveResources.url("index", "html") else {
            transport?.updateCatalog(ready: false, failed: true)
            return
        }
        transport?.updateCatalog(ready: false)
        web?.loadFileURL(html, allowingReadAccessTo: html.deletingLastPathComponent())
    }

    func setCatalogActive(_ active: Bool) {
        guard catalogActive != active else { return }
        catalogActive = active
        // A representable update must finish before publishing observable state.
        DispatchQueue.main.async { [weak self] in
            guard let self, self.catalogActive == active, self.web != nil else { return }
            if active {
                if self.transport?.catalogReady == true {
                    self.publishListening()
                    self.openReadyCatalog()
                }
            } else {
                self.cancelPlexSearch()
                self.stopComparisonPreview(notify: true)
                self.cancelAlbumResume()
                self.playerController.pause()
                if self.listening.update(self.lastPlayerState, checkpoint: true) { self.publishListening() }
                if let focused = self.window?.firstResponder as? NSView, focused.isDescendant(of: self.web) {
                    self.window?.makeFirstResponder(nil)
                }
            }
        }
    }

    private func openReadyCatalog() {
        handlePlex(["action": "status"])
        if !checkedCatalogOnOpen {
            checkedCatalogOnOpen = true
            startCatalogUpdate()
        }
    }

    @objc func openSettings() { web.evaluateJavaScript("window.macOpenSettings?.()", completionHandler: nil) }

    private func chooseCustomBackground() {
        guard let window, window.attachedSheet == nil, !importingCustomBackground else { return }
        let picker = NSOpenPanel()
        picker.prompt = "Choose Background"
        picker.allowedContentTypes = [.image]
        picker.canChooseDirectories = false
        picker.beginSheetModal(for: window) { [weak self] response in
            guard response == .OK, let source = picker.url, let self else { return }
            self.importingCustomBackground = true
            self.publishCustomBackground(message: "Importing photo…")
            let destination = self.customBackgroundURL
            DispatchQueue.global(qos: .userInitiated).async { [weak self] in
                var errorMessage = ""
                do {
                    let image = try CustomBackground.jpeg(CustomBackground.read(source))
                    try CustomBackground.install(image, at: destination)
                } catch { errorMessage = error.localizedDescription }
                let message = errorMessage
                DispatchQueue.main.async {
                    self?.importingCustomBackground = false
                    self?.publishCustomBackground(message: message)
                }
            }
        }
    }

    private func removeCustomBackground() {
        guard !importingCustomBackground else { return }
        var errorMessage = ""
        do { try FileManager.default.removeItem(at: customBackgroundURL) }
        catch let error as CocoaError where error.code == .fileNoSuchFile {}
        catch { errorMessage = error.localizedDescription }
        publishCustomBackground(message: errorMessage)
    }

    private func publishCustomBackground(message: String) {
        let arguments = javascriptJSON([customBackgroundDataURL(), message])
        web.evaluateJavaScript("window.setCustomBackground?.(...\(arguments))", completionHandler: nil)
    }

    private func openAppIconPicker() {
        alert("App Icon", "Choose the app icon in iPlex Settings.")
    }
    @objc func findShow() { web.evaluateJavaScript("document.getElementById('search').focus()", completionHandler: nil) }
    @objc func zoomIn() { setCatalogZoom(min(2, web.pageZoom + 0.1)) }
    @objc func zoomOut() { setCatalogZoom(max(0.6, web.pageZoom - 0.1)) }
    @objc func resetZoom() { setCatalogZoom(1) }
    func alert(_ title: String, _ message: String) {
        let alert = NSAlert(); alert.messageText = title; alert.informativeText = message
        if let window { alert.beginSheetModal(for: window) }
    }
    func catalogSource(showID requestedShowID: Int? = nil, sourceID: Int) -> CatalogSourceContext? {
        guard sourceID > 0, let shows = activeCatalog["shows"] as? [[String: Any]] else { return nil }
        for show in shows {
            guard let showID = integer(show["id"]), requestedShowID == nil || showID == requestedShowID,
                  let sources = show["sources"] as? [[String: Any]] else { continue }
            let onDrive = sources.filter { $0["status"] as? String == "OTD" }
            for source in onDrive where integer(source["id"]) == sourceID {
                let label = source["version"] as? String ?? ""
                guard label.range(of: "^V\\.[0-9]{1,3}$", options: .regularExpression) != nil,
                      let version = Int(label.dropFirst(2)) else { return nil }
                return CatalogSourceContext(
                    showID: showID, sourceID: sourceID,
                    date: show["date"] as? String ?? "",
                    venue: show["venue"] as? String ?? "",
                    city: [show["city"] as? String, show["state"] as? String, show["country"] as? String]
                        .compactMap { $0 }.filter { !$0.isEmpty }.joined(separator: ", "),
                    versionLabel: label, version: version,
                    allowsUnversionedPlexAlbum: onDrive.count == 1,
                    hasAmbiguousPlexVersion: onDrive.contains { row in
                        guard integer(row["id"]) != sourceID, let other = row["version"] as? String,
                              other.hasPrefix("V.") else { return false }
                        return Int(other.dropFirst(2)) == version
                    }
                )
            }
        }
        return nil
    }
    func integer(_ value: Any?) -> Int? {
        if let value = value as? Int { return value }
        if let value = value as? NSNumber { return value.intValue }
        if let value = value as? String { return Int(value) }
        return nil
    }
    func payload(_ value: String) -> [String: Any]? {
        guard let data = value.data(using: .utf8), data.count <= 128 * 1024 else { return nil }
        return try? JSONSerialization.jsonObject(with: data) as? [String: Any]
    }
    func evaluateCallback(_ name: String, _ value: Any) {
        guard ["macLiveLinks", "macPlayerState", "macContinueListening", "macLibraryState", "macDownloadState", "macPlexState",
               "macVisualizerLevels", "macVisualizerWindowState", "macEqualizerState",
               "archiveComparisonTracks", "archivePreviewResult", "archiveAlbumResult"].contains(name) else { return }
        web?.evaluateJavaScript("window.\(name)?.(\(javascriptJSON(value)))", completionHandler: nil)
    }
    private var listeningScope: ArchiveListening.PlexScope? {
        guard let login = UserDefaults.standard.string(forKey: "PlexMediaLoginScope"), !login.isEmpty,
              let server = plexService.preferredServerID, let library = plexService.preferredLibraryID else { return nil }
        return .init(login: login, server: server, library: library)
    }

    private func publishListening() {
        evaluateCallback("macContinueListening", listening.visible(in: listeningScope).map(\.summary))
    }

    private func beginRecording(_ source: ArchiveListening.Source?, title: String = "",
                                showID: Int? = nil, allowUnversionedAlbum: Bool = false) {
        if source != nil { cancelAlbumResume() }
        if listening.update(lastPlayerState, checkpoint: true) { publishListening() }
        listening.begin(source, title: title, showID: showID, allowUnversionedAlbum: allowUnversionedAlbum)
    }

    private func handleListening(_ request: [String: Any]) {
        guard let id = request["id"] as? String, let action = request["action"] as? String,
              let point = listening.visible(in: listeningScope).first(where: { $0.id.uuidString == id }) else { return }
        if action == "remove" {
            listening.remove(point.source)
            publishListening()
            return
        }
        guard action == "play", catalogActive else { return }
        let position = point.position
        switch point.source {
        case .archive(let show, let source):
            handlePlayer(["action": "load", "showId": show, "sourceId": source], resume: position)
        case .library(let source):
            playLibrary(sourceID: source, startTrack: position.index, resume: position)
        case .plex(_, let date, let version):
            searchPlex(date: date, preferredVersion: version, autoplay: true, context: point.title,
                       allowUnversionedAlbum: point.allowUnversionedAlbum, resume: position, showID: point.showID)
        case .album(let id):
            handleAlbum("album", ["albumId": id, "session": -1], resume: position)
        }
    }

    func configurePlayerCallbacks() {
        playerController.onEqualizerAvailability = { [weak self] available in
            self?.evaluateCallback("macEqualizerState", ["available": available as Any? ?? NSNull()])
        }
        playerController.onVisualizerLevels = { [weak self] levels in
            self?.transport?.levels = levels
            self?.evaluateCallback("macVisualizerLevels", levels)
        }
        playerController.onTrackListChange = { [weak self] event in
            guard let self = self else { return }
            let rows = event["tracks"] as? [[String: Any]] ?? []
            self.playerTracks = rows.map { row in
                var item: [String: Any] = ["title": row["title"] as? String ?? "Track"]
                if let duration = row["duration"] { item["durationSeconds"] = duration }
                return item
            }
            self.publishPlayerState()
        }
        playerController.onStateChange = { [weak self] event in
            guard let self else { return }
            let status = event["status"] as? String
            if status == "playing" { self.stopComparisonPreview(notify: true); self.pauseOutsidePlayback?() }
            if status == "idle", self.lastPlayerState["status"] as? String != "idle" { self.beginRecording(nil) }
            if status == "finished", self.lastPlayerState["status"] as? String != "finished",
               let count = event["trackCount"] as? Int, count > 0, event["completedTracks"] as? Int == count,
               let showID = self.listening.showID {
                self.web?.evaluateJavaScript("window.markArchiveShowListened?.(\(showID))", completionHandler: nil)
            }
            if self.listening.update(event) { self.publishListening() }
            self.lastPlayerState = event
            self.publishPlayerState()
        }
    }
    func resetRecordingEQ() {
        transport?.equalizer = .flat
        playerController.setEqualizer(.flat)
        evaluateCallback("macEqualizerState", ["reset": true])
    }
    private func publishVisualizerWindowState() {
        let visible = window?.occlusionState.contains(.visible) == true
        if !visible { playerController.setVisualizerActive(false) }
        evaluateCallback("macVisualizerWindowState", ["visible": visible, "fullScreen": window?.styleMask.contains(.fullScreen) == true])
    }
    func windowDidChangeOcclusionState(_ notification: Notification) { publishVisualizerWindowState() }
    func windowDidEnterFullScreen(_ notification: Notification) { publishVisualizerWindowState() }
    func windowDidExitFullScreen(_ notification: Notification) { publishVisualizerWindowState() }
    func configurePlexCallbacks() {
        plexService.onStatusChange = { [weak self] _ in self?.publishPlexState() }
    }
    func publishPlexState(statusOverride: String? = nil,
                          messageOverride: String? = nil) {
        let status = plexService.status
        let uiStatus: String
        if let statusOverride = statusOverride { uiStatus = statusOverride }
        else if status.phase == "authorizing" || status.phase == "loadingServers" { uiStatus = "connecting" }
        else if status.phase == "failed" { uiStatus = status.connected ? "connected" : "error" }
        else { uiStatus = status.connected ? "connected" : "disconnected" }
        let serverRows = plexServers.map { server in
            ["id": server.id, "name": server.name,
             "selected": server.id == status.selectedServerID] as [String: Any]
        }
        let matchRows = plexMatchOrder.compactMap { id -> [String: Any]? in
            guard let match = plexMatches[id] else { return nil }
            let duration = match.tracks.compactMap(\.duration).reduce(0, +)
            var row: [String: Any] = [
                "id": id, "title": match.collection,
                "subtitle": "\(match.tracks.count) tracks · archive v\(match.version)"
            ]
            if duration > 0 { row["durationSeconds"] = duration }
            return row
        }
        var value: [String: Any] = [
            "status": uiStatus, "message": messageOverride ?? status.message,
            "searching": plexSearching, "servers": serverRows, "matches": matchRows,
            "libraries": plexLibraries.map { ["id": $0.id, "name": $0.name, "selected": $0.id == status.selectedLibraryID] as [String: Any] },
            "loadingLibraries": plexLoadingLibraries, "libraryMessage": plexLibraryMessage
        ]
        if let selected = status.selectedLibraryID, plexLibraries.contains(where: { $0.id == selected }) {
            value["libraryId"] = selected
        }
        if let id = status.selectedServerID { value["serverId"] = id }
        if let name = status.selectedServerName { value["serverName"] = name }
        evaluateCallback("macPlexState", value)
        publishListening()
    }
    func beginPlexConnection() {
        cancelPlexSearch()
        clearPlexLibraries()
        plexAuthorizationGeneration += 1
        let generation = plexAuthorizationGeneration
        plexAuthorizationDeadline = Date().addingTimeInterval(5 * 60)
        plexServers = []; plexMatches = [:]; plexMatchOrder = []; plexSearching = false
        publishPlexState(statusOverride: "connecting", messageOverride: "Opening Plex sign-in…")
        plexService.beginConnection { [weak self] result in
            guard let self = self, generation == self.plexAuthorizationGeneration else { return }
            switch result {
            case .failure(let error):
                guard (error as? PlexServiceError)?.isCancellation != true else { return }
                let state = self.plexService.status.connected ? "connected" : "error"
                self.publishPlexState(statusOverride: state, messageOverride: error.localizedDescription)
            case .success(let session):
                guard NSWorkspace.shared.open(session.authorizationURL) else {
                    let state = self.plexService.status.connected ? "connected" : "error"
                    self.publishPlexState(statusOverride: state, messageOverride: "The Plex sign-in page could not be opened.")
                    return
                }
                self.publishPlexState(statusOverride: "connecting", messageOverride: "Finish signing in with Plex in your browser…")
                self.pollPlexConnection(pinID: session.pinID, generation: generation)
            }
        }
    }
    func pollPlexConnection(pinID: Int, generation: Int) {
        guard generation == plexAuthorizationGeneration else { return }
        guard Date() < plexAuthorizationDeadline else {
            let state = plexService.status.connected ? "connected" : "error"
            publishPlexState(statusOverride: state, messageOverride: "Plex sign-in timed out. Choose Connect Plex to try again.")
            return
        }
        plexService.pollConnection(pinID: pinID) { [weak self] result in
            guard let self = self, generation == self.plexAuthorizationGeneration else { return }
            switch result {
            case .failure(let error):
                guard (error as? PlexServiceError)?.isCancellation != true else { return }
                let state = self.plexService.status.connected ? "connected" : "error"
                self.publishPlexState(statusOverride: state, messageOverride: error.localizedDescription)
            case .success(.pending):
                DispatchQueue.main.asyncAfter(deadline: .now() + 1.5) { [weak self] in
                    self?.pollPlexConnection(pinID: pinID, generation: generation)
                }
            case .success(.connected): self.refreshPlexServers()
            }
        }
    }
    func refreshPlexServers(completion: (() -> Void)? = nil) {
        cancelPlexSearch()
        clearPlexLibraries()
        plexService.refreshServers { [weak self] result in
            guard let self = self else { return }
            switch result {
            case .success(let servers):
                self.plexServers = servers
                self.refreshPlexLibraries(completion: completion)
            case .failure(let error):
                guard (error as? PlexServiceError)?.isCancellation != true else { return }
                let state = self.plexService.status.connected ? "connected" : "error"
                self.publishPlexState(statusOverride: state, messageOverride: error.localizedDescription)
            }
        }
    }
    func clearPlexLibraries() {
        plexLibraryGeneration += 1
        plexLibraries = []
        plexLibraryMessage = ""
        plexLoadingLibraries = false
        plexMatches = [:]
        plexMatchOrder = []
    }
    func refreshPlexLibraries(completion: (() -> Void)? = nil) {
        guard let server = plexService.status.selectedServerID else {
            publishPlexState(messageOverride: "Choose a server in iPlex Settings.")
            return
        }
        cancelPlexSearch()
        clearPlexLibraries()
        let generation = plexLibraryGeneration
        plexLoadingLibraries = true
        publishPlexState()
        plexService.refreshLibraries { [weak self] result in
            guard let self = self, self.plexLibraryGeneration == generation,
                  self.plexService.status.selectedServerID == server else { return }
            self.plexLoadingLibraries = false
            switch result {
            case .success(let libraries):
                self.plexLibraries = libraries
                if libraries.isEmpty {
                    self.plexLibraryMessage = "No music libraries are available to this Plex account on this server."
                }
            case .failure(let error):
                self.plexLibraryMessage = error.localizedDescription
            }
            self.publishPlexState()
            if case .success = result { completion?() }
        }
    }
    func stopPlexPlayback() {
        guard playerUsesPlex else { return }
        playerUsesPlex = false
        playerClosed = true
        playerController.stop()
        publishPlayerState(overrideStatus: "closed")
    }
    func plexDateAndVersion(_ rawQuery: String) -> (date: String, version: Int?)? {
        let query = rawQuery.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !query.isEmpty, query.count <= 300 else { return nil }
        let range = NSRange(query.startIndex..., in: query)
        let dateExpression = try! NSRegularExpression(pattern: "[0-9]{4}-[0-9]{2}-[0-9]{2}")
        var date: String?
        if let match = dateExpression.firstMatch(in: query, range: range),
           let matchRange = Range(match.range, in: query) { date = String(query[matchRange]) }
        if date == nil, let shows = activeCatalog["shows"] as? [[String: Any]] {
            let needle = query.folding(options: [.caseInsensitive, .diacriticInsensitive], locale: .current)
            let dates = Set(shows.compactMap { show -> String? in
                let fields = [show["venue"], show["city"], show["state"], show["country"]]
                    .compactMap { $0 as? String }.joined(separator: " ")
                    .folding(options: [.caseInsensitive, .diacriticInsensitive], locale: .current)
                return fields.contains(needle) ? show["date"] as? String : nil
            })
            if dates.count == 1 { date = dates.first }
        }
        guard let date = date else { return nil }
        let versionExpression = try! NSRegularExpression(pattern: "(?i)(?:\\.v|\\bv\\.?|version\\s*)([0-9]{1,3})")
        var version: Int?
        if let match = versionExpression.firstMatch(in: query, range: range),
           let versionRange = Range(match.range(at: 1), in: query) { version = Int(query[versionRange]) }
        return (date, version)
    }
    func cancelPlexSearch(closePendingPlayer: Bool = true) {
        plexSearchGeneration += 1
        let pendingPlayer = plexAutoplaySearch
        plexService.cancelSearch()
        plexSearching = false
        plexAutoplaySearch = false
        if closePendingPlayer && pendingPlayer && !playerUsesPlex {
            playerClosed = true
            playerController.stop()
            publishPlayerState(overrideStatus: "closed")
        }
    }
    func rememberPlexMatch(_ result: PlexSearchResult) -> String {
        let id = UUID().uuidString
        plexMatches[id] = result
        plexMatchOrder.removeAll { $0 == id }
        plexMatchOrder.insert(id, at: 0)
        if plexMatchOrder.count > 20 {
            for expired in plexMatchOrder.dropFirst(20) { plexMatches.removeValue(forKey: expired) }
            plexMatchOrder = Array(plexMatchOrder.prefix(20))
        }
        return id
    }
    func searchPlex(date: String, preferredVersion: Int?, autoplay: Bool, context: String? = nil,
                    allowUnversionedAlbum: Bool = false, resume: DesktopResumePosition? = nil,
                    refreshSelection: Bool = true, showID: Int? = nil) {
        let scope = listeningScope
        if openPlexSettings != nil {
            guard plexService.hasStoredAccount, plexService.preferredLibraryID != nil else {
                if autoplay { openPlexSettings?() }
                else { publishPlexState(messageOverride: "Choose a Tool Drive library in iPlex Settings.") }
                return
            }
            if refreshSelection && (plexService.status.selectedServerID != plexService.preferredServerID ||
                                    plexService.status.selectedLibraryID != plexService.preferredLibraryID) {
                refreshPlexServers { [weak self] in
                    guard let self, self.catalogActive, scope == self.listeningScope else { return }
                    self.searchPlex(date: date, preferredVersion: preferredVersion, autoplay: autoplay,
                                     context: context, allowUnversionedAlbum: allowUnversionedAlbum, resume: resume,
                                     refreshSelection: false, showID: showID)
                }
                return
            }
        }
        guard plexService.status.connected else {
            if autoplay { alert("Stream from Plex", "Connect your Plex account using the Plex button in the toolbar.") }
            publishPlexState(statusOverride: "disconnected", messageOverride: "Connect Plex before searching your archive.")
            return
        }
        guard !plexLoadingLibraries, let libraryID = plexService.status.selectedLibraryID,
              plexLibraries.contains(where: { $0.id == libraryID }) else {
            if autoplay { alert("Stream from Plex", "Choose your server and music library using the Plex button in the toolbar.") }
            publishPlexState(messageOverride: "Choose a Plex music library before searching.")
            return
        }
        cancelPlexSearch()
        plexSearchGeneration += 1
        let searchGeneration = plexSearchGeneration
        if autoplay {
            cancelAlbumResume()
            playerController.stop()
            playerClosed = false
            playerUsesPlex = false
            playerContextLabel = context ?? "TOOL \(date) · Plex"
            playerTracks = []
            lastPlayerState = ["status": "loading", "message": "Searching your Plex archive…"]
            publishPlayerState()
        }
        plexSearching = true
        plexAutoplaySearch = autoplay
        if !autoplay { plexMatches = [:]; plexMatchOrder = [] }
        let versionText = preferredVersion.map { ".v\($0)" } ?? ""
        publishPlexState(messageOverride: "Searching Plex for tool\(date)\(versionText)…")
        plexService.search(showDate: date, preferredVersion: preferredVersion, allowUnversionedAlbum: allowUnversionedAlbum) { [weak self] result in
            guard let self = self, searchGeneration == self.plexSearchGeneration else { return }
            guard self.listeningScope == scope else {
                self.cancelPlexSearch()
                self.publishPlexState()
                return
            }
            self.plexSearching = false
            self.plexAutoplaySearch = false
            switch result {
            case .failure(let error):
                self.publishPlexState(messageOverride: error.localizedDescription)
                if autoplay {
                    self.lastPlayerState = ["status": "failed", "message": error.localizedDescription]
                    self.playerClosed = false
                    self.publishPlayerState()
                }
            case .success(let match):
                _ = self.rememberPlexMatch(match)
                self.publishPlexState(messageOverride: "Found the exact archive recording on Plex.")
                if autoplay {
                    self.playPlexMatch(match, context: context, resume: resume, showID: showID,
                                       allowUnversionedAlbum: allowUnversionedAlbum)
                }
            }
        }
    }
    func playPlexMatch(_ match: PlexSearchResult, context: String? = nil, resume: DesktopResumePosition? = nil,
                       showID: Int? = nil, allowUnversionedAlbum: Bool = false) {
        let source = listeningScope.map { ArchiveListening.Source.plex($0, date: match.showDate, version: match.version) }
        beginRecording(source, title: context ?? match.collection, showID: showID, allowUnversionedAlbum: allowUnversionedAlbum)
        resetRecordingEQ()
        playerClosed = false
        playerUsesPlex = true
        playerContextLabel = context ?? match.collection
        playerTracks = []
        lastPlayerState = ["status": "loading", "message": "Opening direct audio from Plex…"]
        publishPlayerState()
        playerController.loadPlexResult(match, resume: resume)
    }
    func handlePlex(_ request: [String: Any]) {
        guard !testing, let action = request["action"] as? String else { return }
        if let openPlexSettings {
            switch action {
            case "openSettings": openPlexSettings(); return
            case "status":
                guard catalogActive else { return }
                if plexService.hasStoredAccount {
                    if plexService.status.phase != "loadingServers" && !plexLoadingLibraries &&
                        (plexServers.isEmpty || plexService.status.selectedServerID != plexService.preferredServerID ||
                         plexService.status.selectedLibraryID != plexService.preferredLibraryID) {
                        refreshPlexServers()
                    } else {
                        publishPlexState()
                    }
                } else {
                    clearPlexLibraries()
                    publishPlexState(statusOverride: "disconnected", messageOverride: "Connect Plex in iPlex Settings.")
                }
                return
            case "connect", "disconnect", "servers", "selectServer", "refreshLibraries", "selectLibrary": return
            default: break
            }
        }
        switch action {
        case "status":
            let status = plexService.status
            if status.connected && status.phase != "loadingServers" && status.phase != "authorizing" {
                if plexServers.isEmpty { refreshPlexServers(); return }
                if status.selectedServerID != nil && plexLibraries.isEmpty && !plexLoadingLibraries && plexLibraryMessage.isEmpty {
                    refreshPlexLibraries()
                    return
                }
            }
            publishPlexState()
        case "connect": beginPlexConnection()
        case "disconnect":
            clearPlexLibraries()
            plexAuthorizationGeneration += 1
            plexSearchGeneration += 1
            let shouldClosePlexPlayer = playerUsesPlex || plexAutoplaySearch
            plexSearching = false; plexServers = []; plexMatches = [:]; plexMatchOrder = []
            plexAutoplaySearch = false
            plexService.cancelSearch()
            if shouldClosePlexPlayer {
                playerUsesPlex = false
                playerClosed = true
                playerController.stop()
                publishPlayerState(overrideStatus: "closed")
            }
            do { try plexService.disconnect(); publishPlexState() }
            catch { publishPlexState(statusOverride: "error", messageOverride: error.localizedDescription) }
        case "servers": refreshPlexServers()
        case "selectServer":
            guard let id = request["serverId"] as? String, id != plexService.status.selectedServerID,
                  plexServers.contains(where: { $0.id == id }) else { return }
            cancelPlexSearch()
            do {
                try plexService.selectServer(id: id)
                stopPlexPlayback()
                refreshPlexLibraries()
            } catch {
                publishPlexState(statusOverride: plexService.status.connected ? "connected" : "error",
                                 messageOverride: error.localizedDescription)
            }
        case "refreshLibraries":
            refreshPlexLibraries()
        case "selectLibrary":
            guard !plexLoadingLibraries, let id = request["libraryId"] as? String,
                  id != plexService.status.selectedLibraryID, plexLibraries.contains(where: { $0.id == id }) else { return }
            cancelPlexSearch()
            do {
                try plexService.selectLibrary(id: id)
                plexMatches = [:]
                plexMatchOrder = []
                plexLibraryMessage = ""
                stopPlexPlayback()
            } catch {
                plexLibraryMessage = error.localizedDescription
            }
            publishPlexState()
        case "search":
            guard let query = request["query"] as? String, let parsed = plexDateAndVersion(query) else {
                plexSearching = false
                publishPlexState(messageOverride: "Enter a show date such as 1993-06-23. A venue works when it identifies one catalog show.")
                return
            }
            searchPlex(date: parsed.date, preferredVersion: parsed.version, autoplay: false)
        case "play":
            guard let showID = integer(request["showId"]), let sourceID = integer(request["sourceId"]),
                  let source = catalogSource(showID: showID, sourceID: sourceID) else {
                alert("Stream from Plex", "This recording is no longer in the catalog.")
                return
            }
            guard !source.hasAmbiguousPlexVersion else {
                if plexAutoplaySearch { cancelPlexSearch() }
                alert("Stream from Plex", "Multiple recordings for this date share \(source.versionLabel). Plex can’t identify which one you chose.")
                return
            }
            searchPlex(date: source.date, preferredVersion: source.version, autoplay: true,
                       context: source.displayContext + " · Plex", allowUnversionedAlbum: source.allowsUnversionedPlexAlbum,
                       showID: source.showID)
        case "playMatch":
            if openPlexSettings != nil,
               !plexService.hasStoredAccount || plexService.status.selectedServerID != plexService.preferredServerID ||
               plexService.status.selectedLibraryID != plexService.preferredLibraryID {
                handlePlex(["action": "status"])
                return
            }
            guard let id = request["matchId"] as? String, let match = plexMatches[id] else { return }
            if plexAutoplaySearch { cancelPlexSearch() }
            playPlexMatch(match)
        default: break
        }
    }
    func publishPlayerState(overrideStatus: String? = nil) {
        let nativeStatus = lastPlayerState["status"] as? String ?? "idle"
        let mappedStatus: String
        if let overrideStatus = overrideStatus { mappedStatus = overrideStatus }
        else if playerClosed || nativeStatus == "idle" { mappedStatus = "closed" }
        else if nativeStatus == "failed" { mappedStatus = "error" }
        else if nativeStatus == "buffering" && playerTracks.isEmpty { mappedStatus = "loading" }
        else { mappedStatus = nativeStatus }
        var state: [String: Any] = [
            "visible": !playerClosed && mappedStatus != "closed",
            "status": mappedStatus,
            "title": lastPlayerState["title"] as? String ?? (mappedStatus == "loading" ? "Loading recording…" : "Nothing playing"),
            "context": playerContextLabel,
            "message": lastPlayerState["message"] as? String ?? "",
            "elapsed": lastPlayerState["elapsed"] ?? 0,
            "duration": lastPlayerState["duration"] ?? NSNull(),
            "trackIndex": lastPlayerState["trackIndex"] ?? -1,
            "canPrevious": lastPlayerState["canPrevious"] ?? false,
            "canNext": lastPlayerState["canNext"] ?? false,
            "tracks": playerTracks
        ]
        if mappedStatus == "error" { state["error"] = lastPlayerState["message"] as? String ?? "Playback unavailable" }
        transport?.update(state)
        evaluateCallback("macPlayerState", state)
    }
    func handleLive(_ request: [String: Any]) {
        guard let action = request["action"] as? String else { return }
        switch action {
        case "compare", "cancelComparison", "preview", "stopPreview":
            handleComparison(action, request)
            return
        case "album", "cancelAlbum":
            handleAlbum(action, request)
            return
        default: break
        }
        if action == "resolve" {
            guard let showID = integer(request["showId"]),
                  let requested = request["sources"] as? [[String: Any]], requested.count <= 100 else { return }
            let contexts = requested.compactMap { source -> CatalogSourceContext? in
                guard let sourceID = integer(source["id"]) else { return nil }
                return catalogSource(showID: showID, sourceID: sourceID)
            }
            if testing {
                let rows = contexts.map { ["sourceId": $0.sourceID, "downloadAvailable": false,
                                           "message": "Live links disabled during the offline self-test"] as [String: Any] }
                evaluateCallback("macLiveLinks", ["showId": showID, "sources": rows])
                return
            }
            liveLinkService.loadDownloadLinks { [weak self] result in
                guard let self = self else { return }
                var rows = [[String: Any]]()
                switch result {
                case .success(let links):
                    self.liveDownloadLinks = links
                    rows = contexts.map { context in
                        ["sourceId": context.sourceID,
                         "downloadAvailable": links[context.showID]?[context.sourceID] != nil,
                         "message": links[context.showID]?[context.sourceID] == nil ? "No original download link published" : ""]
                    }
                case .failure(let error):
                    rows = contexts.map { ["sourceId": $0.sourceID, "downloadAvailable": false,
                                           "message": "Live links unavailable: \(error.localizedDescription)"] }
                }
                self.evaluateCallback("macLiveLinks", ["showId": showID, "sources": rows])
            }
        } else if action == "openDownload", let sourceID = integer(request["sourceId"]),
                  let context = catalogSource(sourceID: sourceID) {
            openDownloadLink(context)
        }
    }

    private func stopComparisonPreview(notify: Bool = false) {
        guard let request = comparisonPlaying else { return }
        comparisonPlaying = nil
        comparisonPreview.stop()
        if notify { evaluateCallback("archivePreviewResult", ["request": request, "ended": true]) }
    }

    private func handleComparison(_ action: String, _ request: [String: Any]) {
        guard let session = integer(request["session"]), session > 0 else { return }
        if action == "compare" {
            guard let showID = integer(request["showId"]),
                  let ids = request["ids"] as? [Int], (2...24).contains(ids.count) else { return }
            stopComparisonPreview()
            comparisonSession = session
            comparisonManifests.removeAll()
            let recordings = ids.compactMap { catalogSource(showID: showID, sourceID: $0)?.archiveRecording }
            compareRequests.load(recordings) { [weak self] results in
                guard let self, self.comparisonSession == session else { return }
                self.comparisonManifests = results
                let rows = results.map { recording, tracks in
                    ["sourceId": recording.sourceID, "tracks": tracks.map(\.comparisonSummary)] as [String: Any]
                }
                self.evaluateCallback("archiveComparisonTracks", ["session": session, "sources": rows])
            }
        } else if comparisonSession == session {
            stopComparisonPreview()
            if action == "cancelComparison" {
                compareRequests.cancel()
                comparisonManifests.removeAll()
                comparisonSession = nil
            } else if action == "preview", let sourceID = integer(request["sourceId"]),
                      let number = integer(request["trackNumber"]), let id = integer(request["previewRequest"]),
                      let track = comparisonManifests.first(where: { $0.key.sourceID == sourceID })?.value
                        .first(where: { $0.number == number }) {
                playerController.pause()
                comparisonPlaying = id
                comparisonPreview.play(track.url) { [weak self] message in
                    guard let self, self.comparisonPlaying == id else { return }
                    self.comparisonPlaying = nil
                    self.evaluateCallback("archivePreviewResult", ["request": id, "ended": true, "error": message ?? ""])
                }
            }
        }
    }

    private func cancelAlbumResume() {
        if resumingAlbum { handleAlbum("cancelAlbum", [:]) }
    }

    private func handleAlbum(_ action: String, _ request: [String: Any], resume: DesktopResumePosition? = nil) {
        resumingAlbum = resume != nil
        albumOperation?.cancel()
        albumOperation = nil
        albumRequests.cancel()
        albumSelection = nil
        guard action == "album", let id = request["albumId"] as? String,
              let album = LiveAlbum.all.first(where: { $0.id == id }),
              let session = integer(request["session"]) else { return }
        let operation = UpdateOperation()
        albumOperation = operation
        DispatchQueue.global(qos: .utility).async { [weak self] in
            let result = Result { try LiveAlbumTracklist.fetch(album, using: operation) }
            DispatchQueue.main.async {
                guard let self, self.albumOperation === operation else { return }
                self.albumOperation = nil
                switch result {
                case .success(let tracklist):
                    self.albumSelection = (album, tracklist, session)
                    if let resume {
                        self.playLiveAlbum(["session": session], resume: resume)
                        return
                    }
                    let tracks = tracklist.orderedTracks.map { row in
                        ["title": row.title, "order": row.trackOrder, "available": row.recordingId != nil,
                         "date": row.showDate ?? "", "venue": row.venue ?? ""] as [String: Any]
                    }
                    self.evaluateCallback("archiveAlbumResult", ["session": session, "tracks": tracks,
                                                               "refreshedAt": tracklist.refreshedAt ?? ""])
                case .failure:
                    if resume != nil {
                        self.cancelAlbumResume()
                        self.alert("Live album unavailable", "Couldn’t load the live tracklist. Check your connection and try again.")
                    } else {
                        self.evaluateCallback("archiveAlbumResult", ["session": session, "error": "Couldn’t load the live tracklist. Check your connection and try again."])
                    }
                }
            }
        }
    }

    private func playLiveAlbum(_ request: [String: Any], resume: DesktopResumePosition? = nil) {
        guard let selection = albumSelection, integer(request["session"]) == selection.session else { return }
        let start = integer(request["order"])
        let rows = selection.tracklist.orderedTracks.compactMap { row -> (LiveAlbumTrack, ArchiveRecording)? in
            guard let id = row.recordingId, let source = catalogSource(sourceID: id),
                  source.date == row.showDate, source.version == row.version else { return nil }
            return (row, source.archiveRecording)
        }
        albumRequests.load(rows.map { $0.1 }) { [weak self] manifests in
            guard let self, self.albumSelection?.session == selection.session else { return }
            let found = LiveAlbumTracklist.playable(rows, in: manifests)
            let index = start == nil ? 0 : found.firstIndex { $0.row == start }
            guard !found.isEmpty, let index else {
                if resume != nil {
                    self.cancelAlbumResume()
                    self.alert("Live album unavailable", "Check your connection and catalog updates.")
                } else {
                    self.evaluateCallback("archiveAlbumResult", ["session": selection.session, "playError": "This selection couldn’t be played. Check your connection and catalog updates."])
                }
                return
            }
            if self.plexAutoplaySearch { self.cancelPlexSearch() }
            self.playerClosed = false
            self.playerUsesPlex = false
            self.beginRecording(.album(selection.album.id), title: selection.album.title)
            self.playerContextLabel = "The TDP Live Album"
            self.resetRecordingEQ()
            if resume == nil { self.evaluateCallback("archiveAlbumResult", ["session": selection.session, "started": true]) }
            self.playerController.loadArchiveAlbum(found.map(\.track), title: selection.album.title, startTrack: index, resume: resume)
        }
    }
    func openDownloadLink(_ context: CatalogSourceContext) {
        let open: (LiveMediaService.DownloadLinks) -> Void = { [weak self] links in
            guard let url = links[context.showID]?[context.sourceID] else {
                self?.alert("Download unavailable", "The Tool Drive Project has not published an original download link for this source.")
                return
            }
            guard let self = self else { return }
            if #available(macOS 11.3, *), let library = self.libraryController {
                if let existing = self.downloadBrowsers[context.sourceID] as? DownloadBrowser {
                    existing.show()
                    return
                }
                do {
                    let browser = try DownloadBrowser(library: library, source: context.libraryDescriptor, folderURL: url)
                    browser.setExclusiveGlass(self.exclusiveGlassActive)
                    browser.onProgress = { [weak self] progress in
                        self?.publishDownload(sourceID: context.sourceID, status: "downloading",
                                              progress: progress.fraction, message: progress.message,
                                              title: context.displayContext)
                    }
                    browser.onCompletion = { [weak self] result in
                        switch result {
                        case .success:
                            self?.publishDownload(sourceID: context.sourceID, status: "complete", progress: 1,
                                                  message: "Saved original audio to Library", title: context.displayContext)
                            self?.publishLibrary()
                        case .failure(let error):
                            let status: String
                            if case LibraryError.canceled = error { status = "cancelled" } else { status = "failed" }
                            self?.publishDownload(sourceID: context.sourceID, status: status, progress: 0,
                                                  message: error.localizedDescription, title: context.displayContext)
                        }
                    }
                    browser.onClose = { [weak self, weak browser] in
                        guard let self = self, let browser = browser,
                              self.downloadBrowsers[context.sourceID] === browser else { return }
                        self.downloadBrowsers.removeValue(forKey: context.sourceID)
                    }
                    self.downloadBrowsers[context.sourceID] = browser
                    browser.show()
                } catch {
                    self.alert("Download unavailable", error.localizedDescription)
                }
            } else {
                NSWorkspace.shared.open(url)
            }
        }
        if !liveDownloadLinks.isEmpty { open(liveDownloadLinks); return }
        liveLinkService.loadDownloadLinks { [weak self] result in
            switch result {
            case .success(let links): self?.liveDownloadLinks = links; open(links)
            case .failure(let error): self?.alert("Download unavailable", error.localizedDescription)
            }
        }
    }
    func handlePlayer(_ request: [String: Any], resume: DesktopResumePosition? = nil) {
        guard let action = request["action"] as? String else { return }
        switch action {
        case "loadAlbum": playLiveAlbum(request)
        case "load":
            guard let showID = integer(request["showId"]), let sourceID = integer(request["sourceId"]),
                  let context = catalogSource(showID: showID, sourceID: sourceID) else {
                lastPlayerState = ["status": "failed", "message": "This recording is not currently streamable."]
                playerClosed = false; publishPlayerState(); return
            }
            if plexAutoplaySearch { cancelPlexSearch() }
            playerClosed = false
            playerUsesPlex = false
            beginRecording(.archive(show: showID, source: sourceID), title: context.displayContext, showID: showID)
            playerContextLabel = context.displayContext
            playerTracks = []
            lastPlayerState = ["status": "loading", "message": "Loading tracks from the Tool Drive Project…"]
            publishPlayerState()
            resetRecordingEQ()
            playerController.loadLiveSource(showID: context.showID, sourceID: context.sourceID,
                                             date: context.date, version: context.version,
                                             venue: context.venue, versionLabel: context.versionLabel,
                                             resume: resume, trackNumber: integer(request["trackNumber"]))
        case "toggle": playerController.toggle()
        case "previous": playerController.previous()
        case "next": playerController.next()
        case "seek":
            if let seconds = (request["seconds"] as? NSNumber)?.doubleValue, seconds.isFinite { playerController.seek(to: seconds) }
        case "playTrack":
            if let index = integer(request["index"]) { playerController.selectTrack(index) }
        case "close":
            cancelAlbumResume()
            if plexAutoplaySearch { cancelPlexSearch(closePendingPlayer: false) }
            playerClosed = true; playerUsesPlex = false
            playerController.stop(); publishPlayerState(overrideStatus: "closed")
        case "playLibrary":
            guard let sourceID = itemSourceID(request) else { return }
            playLibrary(sourceID: sourceID, startTrack: integer(request["trackIndex"]) ?? 0)
        default: break
        }
    }

    func playLibrary(sourceID: Int, startTrack: Int, resume: DesktopResumePosition? = nil) {
        guard let library = libraryController, let entry = library.entry(sourceID: sourceID) else {
            alert("Recording unavailable", "This recording is no longer in the Library."); publishLibrary(); return
        }
        if plexAutoplaySearch { cancelPlexSearch() }
        let sorted = entry.tracks.sorted { ($0.trackNumber, $0.filename) < ($1.trackNumber, $1.filename) }
        let urls = sorted.compactMap { library.trackURL(sourceID: sourceID, trackNumber: $0.trackNumber) }
        guard urls.count == sorted.count, !urls.isEmpty else {
            alert("Recording unavailable", "One or more audio files are missing from this Library recording."); return
        }
        playerClosed = false
        playerUsesPlex = false
        playerContextLabel = [entry.source.date, entry.source.venue, entry.source.version].filter { !$0.isEmpty }.joined(separator: " · ")
        beginRecording(.library(sourceID), title: playerContextLabel, showID: Int(entry.source.showID))
        playerTracks = []
        lastPlayerState = ["status": "loading", "message": "Opening lossless local audio…"]
        publishPlayerState()
        let tracks = zip(sorted, urls).map { track, url in
            LiveTrack(number: track.trackNumber, title: track.title,
                      duration: track.durationSeconds.map(TimeInterval.init), url: url)
        }
        resetRecordingEQ()
        playerController.loadTracks(tracks, collection: playerContextLabel,
                                    startTrack: max(0, min(startTrack, urls.count - 1)), autoplay: true, resume: resume)
    }
    func handleLibrary(_ request: [String: Any]) {
        guard let action = request["action"] as? String, let library = libraryController else {
            evaluateCallback("macLibraryState", ["loading": false, "error": "The Library could not be opened.", "items": []]); return
        }
        switch action {
        case "list": publishLibrary()
        case "refresh":
            do { _ = try library.scanLibrary(); publishLibrary() }
            catch { publishLibrary(error: error.localizedDescription) }
        case "openFolder":
            guard let sourceID = itemSourceID(request), let folder = library.sourceFolder(sourceID: sourceID) else { return }
            NSWorkspace.shared.activateFileViewerSelecting([folder])
        case "remove":
            guard let sourceID = itemSourceID(request) else { return }
            do {
                try library.remove(sourceID: sourceID)
                if listening.remove(.library(sourceID)) { publishListening() }
                publishLibrary()
            }
            catch { publishLibrary(error: "The recording could not be removed. \(error.localizedDescription)") }
        default: break
        }
    }
    func itemSourceID(_ request: [String: Any]) -> Int? {
        if let value = request["itemId"] as? String { return Int(value) }
        return integer(request["itemId"])
    }
    func publishLibrary(error: String = "") {
        guard let library = libraryController else {
            evaluateCallback("macLibraryState", ["loading": false, "error": "The Library could not be opened.", "items": []]); return
        }
        let items = library.listEntries().reversed().map { entry -> [String: Any] in
            let folder = library.sourceFolder(sourceID: entry.source.sourceID)
            let size = entry.tracks.reduce(Int64(0)) { total, track in
                guard let url = library.trackURL(sourceID: entry.source.sourceID, trackNumber: track.trackNumber),
                      let values = try? url.resourceValues(forKeys: [.fileSizeKey]) else { return total }
                return total + Int64(values.fileSize ?? 0)
            }
            return [
                "id": String(entry.source.sourceID), "showId": entry.source.showID,
                "sourceId": entry.source.sourceID, "date": entry.source.date,
                "venue": entry.source.venue, "version": entry.source.version,
                "sizeBytes": size, "folderAvailable": folder != nil,
                "tracks": entry.tracks.sorted { $0.trackNumber < $1.trackNumber }.map { track in
                    var value: [String: Any] = ["title": track.title]
                    if let duration = track.durationSeconds { value["durationSeconds"] = duration }
                    return value
                }
            ]
        }
        evaluateCallback("macLibraryState", ["loading": false, "error": error, "items": Array(items)])
    }
    func handleDownload(_ request: [String: Any]) {
        guard let action = request["action"] as? String, let sourceID = integer(request["sourceId"]) else { return }
        if action == "cancel" {
            downloadResolvers.removeValue(forKey: sourceID)?.cancelAll()
            libraryController?.cancel(sourceID: sourceID)
            publishDownload(sourceID: sourceID, status: "cancelled", progress: 0, message: "Download cancelled")
            return
        }
        guard action == "save", let showID = integer(request["showId"]),
              let context = catalogSource(showID: showID, sourceID: sourceID),
              let library = libraryController else {
            publishDownload(sourceID: sourceID, status: "failed", progress: 0, message: "This recording cannot be saved."); return
        }
        if library.entry(sourceID: sourceID) != nil {
            publishDownload(sourceID: sourceID, status: "complete", progress: 1, message: "Already in Library"); publishLibrary(); return
        }
        guard downloadResolvers[sourceID] == nil else { return }
        let resolver = LiveMediaService()
        downloadResolvers[sourceID] = resolver
        publishDownload(sourceID: sourceID, status: "resolving", progress: 0,
                        message: "Finding tracks…", title: context.displayContext)
        resolver.resolveTracks(showID: showID, sourceID: sourceID, date: context.date, version: context.version) { [weak self, weak resolver] result in
            guard let self = self, let resolver = resolver,
                  self.downloadResolvers[sourceID] === resolver else { return }
            self.downloadResolvers.removeValue(forKey: sourceID)
            switch result {
            case .failure(let error):
                self.publishDownload(sourceID: sourceID, status: "failed", progress: 0,
                                     message: error.localizedDescription, title: context.displayContext)
            case .success(let tracks):
                let downloads = tracks.map {
                    LibraryTrackDownload(trackNumber: $0.number, title: $0.title,
                                         durationSeconds: $0.duration.map { Int($0.rounded()) }, url: $0.url)
                }
                library.saveResolvedSource(context.libraryDescriptor, tracks: downloads, progress: { [weak self] progress in
                    self?.publishDownload(sourceID: sourceID, status: "downloading", progress: progress.fraction,
                                          message: progress.message, title: context.displayContext)
                }, completion: { [weak self] result in
                    switch result {
                    case .success:
                        self?.publishDownload(sourceID: sourceID, status: "complete", progress: 1,
                                              message: "Saved to Library", title: context.displayContext)
                        self?.publishLibrary()
                    case .failure(let error):
                        let status: String
                        if case LibraryError.canceled = error { status = "cancelled" } else { status = "failed" }
                        self?.publishDownload(sourceID: sourceID, status: status, progress: 0,
                                              message: error.localizedDescription, title: context.displayContext)
                    }
                })
            }
        }
    }
    func publishDownload(sourceID: Int, status: String, progress: Double, message: String, title: String = "") {
        evaluateCallback("macDownloadState", ["sourceId": sourceID, "status": status,
                                               "progress": min(1, max(0, progress)),
                                               "message": message, "title": title])
    }
    func userContentController(_ userContentController: WKUserContentController, didReceive message: WKScriptMessage) {
        guard message.frameInfo.isMainFrame, let value = message.body as? String else { return }
        if ["live", "player", "download", "library", "plex"].contains(message.name) {
            guard let request = payload(value) else { return }
            if message.name == "live" { handleLive(request) }
            else if message.name == "player" { handlePlayer(request) }
            else if message.name == "download" { handleDownload(request) }
            else if message.name == "library" { handleLibrary(request) }
            else { handlePlex(request) }
        } else if message.name == "appIconPicker", value == "open" {
            openAppIconPicker()
        } else if message.name == "homePreferences", let preferences = payload(value), value.utf8.count <= 1024 {
            UserDefaults.standard.set(preferences, forKey: "homePreferences")
        } else if message.name == "customBackground" {
            if value == "choose" { chooseCustomBackground() }
            if value == "remove" { removeCustomBackground() }
        } else if message.name == "resumeShow", let request = payload(value) {
            handleListening(request)
        } else if message.name == "theme" {
            if setCatalogTheme(value), exclusiveGlassActive { syncLiquidGlassPage() }
        } else if message.name == "glassStyle", exclusiveGlassActive, let style = payload(value),
                  let accent = style["accent"] as? String, let opacity = style["opacity"] as? Int {
            catalogThemes.setGlassStyle(accent: accent, opacity: opacity)
        } else if message.name == "wallpaper" {
            if setCatalogGlassWallpaper(value) { syncLiquidGlassPage() }
        } else if message.name == "picture" {
            guard ["blue-silhouette", "governors-ball"].contains(value) else { return }
            UserDefaults.standard.set(value, forKey: "frontRowPicture")
        } else if message.name == "logo" {
            guard CatalogLogo.choices.contains(where: { $0.id == value }) else { return }
            if UserDefaults.standard.string(forKey: "catalogTopBarLogo") == nil {
                let previous = UserDefaults.standard.string(forKey: "catalogLogo") ?? "classic"
                let inherited = CatalogLogo.choices.contains { $0.id == previous } ? previous : "classic"
                UserDefaults.standard.set(inherited, forKey: "catalogTopBarLogo")
            }
            UserDefaults.standard.set(value, forKey: "catalogLogo")
        } else if message.name == "topBarLogo" {
            guard CatalogLogo.choices.contains(where: { $0.id == value }) else { return }
            UserDefaults.standard.set(value, forKey: "catalogTopBarLogo")
        } else if message.name == "liquidGlass", ["on", "off"].contains(value) {
            setLiquidGlassEnabled(value == "on")
        } else if message.name == "glassChrome", let state = payload(value) {
            updateGlassChrome(state)
        } else if message.name == "tracklistPosition" {
            guard ["bottom", "left", "right"].contains(value) else { return }
            UserDefaults.standard.set(value, forKey: "tracklistPosition")
        } else if message.name == "equalizer", let request = payload(value) {
            guard let bass = request["bass"] as? Double, let mid = request["mid"] as? Double,
                  let treble = request["treble"] as? Double, let magik = request["magik"] as? Bool,
                  [bass, mid, treble].allSatisfy({ (-10.0...10.0).contains($0) }) else { return }
            playerController.setEqualizer(PlaybackEQSettings(bass: bass, mid: mid, treble: treble, magik: magik))
        } else if message.name == "visualizer", let request = payload(value) {
            switch request["action"] as? String {
            case "listen": playerController.setVisualizerActive(window?.occlusionState.contains(.visible) == true)
            case "idle": playerController.setVisualizerActive(false)
            case "window": publishVisualizerWindowState()
            case "fullscreen": window?.toggleFullScreen(nil)
            case "preset":
                if let id = request["id"] as? String,
                   ["mirroredStage", "stainedGlass", "neonBloom", "mirrorTunnel", "auroraWeave", "obsidianIris"].contains(id) {
                    UserDefaults.standard.set(id, forKey: "visualizerPreset")
                }
            default: break
            }
        } else if message.name == "updates" {
            if value == "catalog" { startCatalogUpdate() } else if value == "app" { startAppUpdate() }
        } else if message.name == "listenedShows" {
            if !testing, let data = value.data(using: .utf8),
               let ids = try? JSONSerialization.jsonObject(with: data) as? [String],
               ids.allSatisfy({ Int($0) != nil }) {
                UserDefaults.standard.set(ids, forKey: "listenedConcertIDs")
            }
        } else if message.name == "savedShows" {
            do {
                guard let data = value.data(using: .utf8), let ids = try JSONSerialization.jsonObject(with: data) as? [String] else { throw CocoaError(.fileWriteUnknown) }
                try FileManager.default.createDirectory(at: dataURL, withIntermediateDirectories: true)
                try JSONSerialization.data(withJSONObject: ids, options: [.prettyPrinted, .sortedKeys]).write(to: savedURL, options: .atomic)
            } catch { alert("Could not save shows", "Your changes are available for this session, but could not be saved to disk. \(error.localizedDescription)") }
        }
    }
    func webView(_ webView: WKWebView, decidePolicyFor navigationAction: WKNavigationAction, decisionHandler: @escaping (WKNavigationActionPolicy) -> Void) {
        let bundled = ArchiveResources.url("index", "html")?.standardizedFileURL
        decisionHandler(navigationAction.request.url?.standardizedFileURL == bundled ? .allow : .cancel)
    }
    func webView(_ webView: WKWebView, didFinish navigation: WKNavigation!) {
        syncLiquidGlassPage()
        publishIPlexAppearance()
        transport?.updateCatalog(ready: true)
        publishListening()
        updateState("catalog", cacheNotice)
        if catalogActive { openReadyCatalog() }
        updateState("app", "Managed in iPlex Settings.")
    }

    func webView(_ webView: WKWebView, didFail navigation: WKNavigation!, withError error: Error) {
        if (error as NSError).code != NSURLErrorCancelled {
            transport?.updateCatalog(ready: false, failed: true)
        }
    }

    func webView(_ webView: WKWebView, didFailProvisionalNavigation navigation: WKNavigation!, withError error: Error) {
        self.webView(webView, didFail: navigation, withError: error)
    }

    func webViewWebContentProcessDidTerminate(_ webView: WKWebView) {
        transport?.updateCatalog(ready: false, failed: true)
    }

    func stop() {
        cancelAlbumResume()
        beginRecording(nil)
        catalogOperation?.cancel()
        NSWorkspace.shared.notificationCenter.removeObserver(self)
        web?.configuration.userContentController.removeAllScriptMessageHandlers()
        plexAuthorizationGeneration += 1
        liveLinkService.cancelAll()
        playerMediaService.cancelAll()
        downloadResolvers.values.forEach { $0.cancelAll() }
        libraryController?.cancelAll()
        if #available(macOS 11.3, *) {
            downloadBrowsers.values.compactMap { $0 as? DownloadBrowser }.forEach { $0.close() }
        }
        playerController.stop()
        plexService.cancelSearch()
    }
}
