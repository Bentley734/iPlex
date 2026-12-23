import ImageIO
import SwiftUI

enum LibraryPageSize: String, CaseIterable, Identifiable {
    static let preferenceKey = "LibraryPageSize"
    case compact = "30", standard = "60", expanded = "120", all = "all"

    var id: Self { self }
    var label: String { self == .all ? "All" : rawValue }
    var batch: Int { Int(rawValue) ?? 120 }
}

@MainActor
final class LibraryModel: ObservableObject {
    @Published private(set) var connected = false
    @Published private(set) var servers: [PlexServer] = []
    @Published private(set) var libraries: [PlexLibrary] = []
    @Published private(set) var serverID = ""
    @Published private(set) var libraryID = ""
    @Published private(set) var toolDriveLibraryID = ""
    @Published private(set) var pins: [MusicEntry] = []
    @Published private(set) var entries: [MusicEntry] = []
    @Published private(set) var selectedGroup: MusicEntry?
    @Published private(set) var selectedDetail: MusicEntry?
    @Published private(set) var tracks: [LiveTrack] = []
    @Published private(set) var playingAlbum: MusicEntry?
    @Published private(set) var playingTracks: [LiveTrack] = []
    @Published private(set) var busy = false
    @Published private(set) var reconnecting = false
    @Published private(set) var pendingCachedOpen: MusicEntry?
    @Published private(set) var more = false
    @Published private(set) var signInURL: URL?
    @Published private(set) var linkCode: String?
    @Published private(set) var state = PlayerState()
    @Published private(set) var playbackVolume = 1.0
    @Published private(set) var playingArtwork: MusicImage? {
        didSet { playingPalette = playingArtwork.flatMap(ArtworkPalette.init) }
    }
    @Published private(set) var playingPalette: ArtworkPalette?
    @Published private(set) var equalizer = PlaybackEQSettings.flat
    @Published private(set) var equalizerAvailable: Bool?
    @Published private(set) var cachingCovers = false
    @Published private(set) var coverCacheStatus = ""
    @Published var message: String?
    @Published private(set) var kind: MusicKind = .albums
    @Published private(set) var visibleKinds = MusicKind.allCases
    @Published private(set) var visibleVideoKinds = PlexVideoKind.allCases
    @Published private var lastVideoSection: PlexVideoKind?
    @Published private(set) var toolDriveSelected = false
    @Published private(set) var downloadsSelected = false
    @Published private(set) var iStreamSelected = false
    @Published private var sectionNames = [String: String]()
    @Published var selectedDownload: OfflineMedia?
    @Published var selectedVideoSearchResult: PlexVideoItem?
    @Published var videoSearchRequest = UUID()
    @Published var selectedCredit: PlexVideoCredit?

    func openVideoSearchResult(_ kind: PlexVideoKind, item: PlexVideoItem) {
        selectVideoSection(kind)
        selectedVideoSearchResult = item
        videoSearchRequest = UUID()
    }

    func searchMusic(_ kind: MusicKind, query: String) async throws -> [MusicEntry] {
        let page = try await request { service.musicEntries(kind: kind, query: query, offset: 0, limit: 15, completion: $0) }
        return page.items
    }

    @Published var query = ""
    @Published var playlistEdit: PlexPlaylistEdit?
    @Published private(set) var savingPlaylistTrack = false
    @Published private(set) var playlistTrackMessage: String?

    let service = PlexService(version: "0.1")
    let player = PlayerController()
    private var operation: Task<Void, Never>?
    private var launchSnapshot: LibrarySnapshot?
    private static let snapshotKey = "LastMusicLibrary"
    private static let musicSectionKey = "LastMusicSection"
    private static let videoSectionKey = "LastVideoSection"
    private static let sectionNamesKey = "LibrarySectionNames"

    var videoSection: PlexVideoKind? { serverID.isEmpty ? nil : lastVideoSection }

    private struct LibrarySnapshot: Codable {
        var server: String
        var library: String
        var servers: [PlexServer]
        var libraries: [PlexLibrary]
        var listings: [MusicKind: [MusicEntry]] = [:]
    }
    private var offset = 0
    private var listingQuery = ""
    private var refreshAfterAlbum = false
    private let artwork = NSCache<NSString, MusicImage>()
    private var artworkRequests = [ArtworkKey: ArtworkRequest]()
    private var artworkCollection = UUID()
    private var playingArtworkKey: ArtworkKey?
    private var originalQueueIDs = Set<UUID>()
    private var cancelCoverCache: (() -> Void)?
    private var cacheGeneration = UUID()

    struct ArtworkKey: Hashable {
        let collection: UUID
        let path: String
    }

    private final class ArtworkRequest {
        var cancel: (() -> Void)?
        var completions = [(MusicImage?) -> Void]()
    }

    // Store media identities only. Resume resolves the collection again to get fresh Plex URLs.
    struct ListeningPoint: Codable, Identifiable {
        let entry: MusicEntry
        let trackID: String
        let occurrence: String?
        let number: Int
        let title: String
        let seconds: Double
        let duration: Double

        var id: String { entry.kind.rawValue + ":" + entry.id }

        func position(in tracks: [LiveTrack], offline: Bool = false) -> DesktopResumePosition? {
            let matches = tracks.indices.filter { index in
                let track = tracks[index]
                if offline { return track.number == number && track.title == title }
                return track.plexID == trackID && (occurrence == nil || track.playlistItemID == occurrence)
            }
            guard let index = matches.count == 1 ? matches.first : matches.first(where: { tracks[$0].number == number }),
                  seconds.isFinite, seconds >= 0, seconds < 86_400,
                  (tracks[index].duration ?? 0) <= 0 || seconds < (tracks[index].duration ?? 0) else { return nil }
            return DesktopResumePosition(index: index, title: tracks[index].title, seconds: seconds)
        }
    }

    @Published private(set) var listening: [ListeningPoint] = []
    @Published private(set) var downloadedListening: [ListeningPoint] = []
    private var queueCollections: [UUID: MusicEntry] = [:]
    private var dismissedCollections = Set<String>()
    private var lastListeningWrite = Date.distantPast
    private var lastListeningTrack: UUID?
    private var listeningScope: String?
    private static let downloadListeningKey = "MusicListening.downloads"

    private func reloadListening() {
        let login = service.videoWatchScope
        listeningScope = login.isEmpty || serverID.isEmpty || libraryID.isEmpty
            ? nil : "MusicListening.\(login).\(serverID).\(libraryID)"
        listening = listeningScope.map(Self.savedListening) ?? []
    }

    private static func savedListening(_ key: String) -> [ListeningPoint] {
        guard let data = UserDefaults.standard.data(forKey: key),
              let rows = try? JSONDecoder().decode([ListeningPoint].self, from: data) else { return [] }
        return Array(rows.filter { $0.seconds.isFinite && (0..<86_400).contains($0.seconds) }.prefix(12))
    }

    private func storeListening(_ rows: [ListeningPoint], offline: Bool) {
        guard let key = offline ? Self.downloadListeningKey : listeningScope else { return }
        if offline { downloadedListening = rows } else { listening = rows }
        if let data = try? JSONEncoder().encode(rows) { UserDefaults.standard.set(data, forKey: key) }
    }

    private func recordListening() {
        guard let track = currentTrack, let entry = queueCollections[track.id] else { return }
        let offline = track.url.isFileURL
        let key = entry.kind.rawValue + ":" + entry.id
        guard !dismissedCollections.contains(key) else { return }
        var rows = offline ? downloadedListening : listening
        if state.status == "finished" {
            if rows.contains(where: { $0.id == key }) {
                storeListening(rows.filter { $0.id != key }, offline: offline)
            }
            return
        }
        let seconds = state.elapsed
        guard state.playing || state.status == "paused", seconds.isFinite, seconds >= 0, seconds < 86_400,
              state.duration <= 0 || seconds < state.duration else { return }
        let previous = rows.first { $0.id == key }
        let changed = lastListeningTrack != track.id
        guard seconds >= 5 || (previous != nil && lastListeningTrack != nil) else { return }
        if !changed && (previous?.seconds == seconds || (state.playing && Date().timeIntervalSince(lastListeningWrite) < 5)) { return }
        guard let id = offline ? String(track.number) : track.plexID else { return }
        let point = ListeningPoint(entry: entry, trackID: id, occurrence: track.playlistItemID,
                                   number: track.number, title: track.title, seconds: seconds, duration: state.duration)
        rows.removeAll { $0.id == key }
        rows.insert(point, at: 0)
        lastListeningTrack = track.id
        lastListeningWrite = Date()
        storeListening(Array(rows.prefix(12)), offline: offline)
    }

    func dismissListening(_ point: ListeningPoint, offline: Bool) {
        dismissedCollections.insert(point.id)
        storeListening((offline ? downloadedListening : listening).filter { $0.id != point.id }, offline: offline)
    }

    func resumeListening(_ point: ListeningPoint, offline: Bool) {
        if offline {
            if let item = MediaDownloads.shared.items.first(where: { $0.id.uuidString == point.entry.id && $0.kind == .music }) {
                playDownload(item)
            } else {
                dismissListening(point, offline: true)
                message = "This download is no longer available."
            }
            return
        }
        guard !reconnecting, let scope = listeningScope else { return }
        perform {
            let queue = try await self.request { self.service.musicTracks(entry: point.entry, completion: $0) }
            try Task.checkCancellation()
            guard self.listeningScope == scope, self.listening.contains(where: { $0.id == point.id }) else { return }
            guard let position = point.position(in: queue) else {
                throw UpdateError("This track has changed. Open the collection to choose another track.")
            }
            self.startQueue(queue, entry: point.entry, index: position.index, autoplay: true, resume: position)
        }
    }

    private func prepareListening(_ tracks: [LiveTrack], entry: MusicEntry) {
        queueCollections.removeAll()
        dismissedCollections.removeAll()
        lastListeningTrack = nil
        for track in tracks { queueCollections[track.id] = entry }
    }

    struct PlayerState {
        var title = ""
        var elapsed = 0.0
        var duration = 0.0
        var status = "idle"
        var playing = false
        var previous = false
        var next = false
        var index: Int?
        var message = ""
        var nextTitle: String?
    }

    init() {
        downloadedListening = Self.savedListening(Self.downloadListeningKey)
        artwork.countLimit = 100
        connected = service.status.connected
        let defaults = UserDefaults.standard
        HeaderBrandChoices.migrateToolDriveLogo(in: defaults)
        sectionNames = defaults.dictionary(forKey: Self.sectionNamesKey) as? [String: String] ?? [:]
        if let saved = defaults.stringArray(forKey: "VisibleMusicSections") {
            let enabled = MusicKind.allCases.filter { saved.contains($0.rawValue) }
            if let first = enabled.first {
                visibleKinds = enabled
                kind = first
            }
        }
        if let saved = defaults.string(forKey: Self.musicSectionKey).flatMap(MusicKind.init(rawValue:)),
           visibleKinds.contains(saved) {
            kind = saved
        }
        if let saved = defaults.stringArray(forKey: "VisibleVideoSections") {
            visibleVideoKinds = PlexVideoKind.allCases.filter { saved.contains($0.rawValue) }
        }
        if let saved = defaults.string(forKey: Self.videoSectionKey).flatMap(PlexVideoKind.init(rawValue:)),
           visibleVideoKinds.contains(saved) {
            lastVideoSection = saved
        }
        toolDriveSelected = defaults.string(forKey: Self.videoSectionKey) == HeaderBrandSection.toolDrive.rawValue
        downloadsSelected = defaults.string(forKey: Self.videoSectionKey) == HeaderBrandSection.downloads.rawValue
        iStreamSelected = defaults.string(forKey: Self.videoSectionKey) == HeaderBrandSection.iStream.rawValue
        serverID = service.rememberedServerID ?? ""
        if let saved = service.rememberedMusicSelection {
            serverID = saved.server
            libraryID = saved.library
            if let data = defaults.data(forKey: Self.snapshotKey),
               let snapshot = try? JSONDecoder().decode(LibrarySnapshot.self, from: data),
               snapshot.server == serverID, snapshot.library == libraryID {
                launchSnapshot = snapshot
                servers = snapshot.servers
                libraries = snapshot.libraries
                entries = snapshot.listings[kind] ?? []
            }
            loadPins()
            reconnecting = true
        }
        if let values = defaults.array(forKey: "PlaybackEqualizer") as? [Double], values.count == 3 {
            equalizer = PlaybackEQSettings(bass: values[0], mid: values[1], treble: values[2],
                                           magik: defaults.bool(forKey: "PlaybackEqualizerMagik"))
            player.setEqualizer(equalizer)
        }
        player.onQueueChange = { [weak self] queue in
            self?.playingTracks = queue
            if queue.isEmpty {
                self?.queueCollections.removeAll()
                self?.playingAlbum = nil
                self?.originalQueueIDs.removeAll()
                self?.playingArtwork = nil
                self?.playingArtworkKey = nil
            }
        }
        player.onEqualizerAvailability = { [weak self] in self?.equalizerAvailable = $0 }
        player.onStateChange = { [weak self] value in
            self?.state = PlayerState(title: value["title"] as? String ?? "", elapsed: value["elapsed"] as? Double ?? 0,
                                      duration: value["duration"] as? Double ?? 0, status: value["status"] as? String ?? "idle",
                                      playing: value["playing"] as? Bool ?? false, previous: value["canPrevious"] as? Bool ?? false,
                                      next: value["canNext"] as? Bool ?? false, index: value["trackIndex"] as? Int,
                                      message: value["message"] as? String ?? "", nextTitle: value["nextTitle"] as? String)
            if value["listeningReady"] as? Bool == true { self?.recordListening() }
            if let index = value["trackIndex"] as? Int { self?.refreshPlayingArtwork(at: index) }
        }
    }

    func restore() {
        guard connected, (reconnecting || servers.isEmpty || service.status.selectedLibraryID == nil), !busy else { return }
        perform {
            defer {
                if !Task.isCancelled, self.reconnecting {
                    self.reconnecting = false
                    self.invalidateArtwork()
                }
            }
            try await self.findServers()
        }
    }

    func signIn() {
        perform {
            let session = try await self.request { self.service.beginConnection(method: .linkCode, completion: $0) }
            try Task.checkCancellation()
            self.signInURL = session.authorizationURL
            self.linkCode = session.code
            defer {
                if !Task.isCancelled {
                    self.signInURL = nil
                    self.linkCode = nil
                }
            }
            let deadline = Date().addingTimeInterval(TimeInterval(min(session.expiresIn, 900)))
            while Date() < deadline {
                try await Task.sleep(for: .seconds(1))
                guard Date() < deadline else { throw PlexServiceError.expiredPIN }
                let poll = try await self.request { self.service.pollConnection(pinID: session.pinID, completion: $0) }
                try Task.checkCancellation()
                if poll == .connected {
                    self.connected = true
                    try await self.findServers()
                    return
                }
            }
            throw PlexServiceError.expiredPIN
        }
    }

    var videoServerReady: Bool { !serverID.isEmpty && service.status.selectedServerID == serverID }

    var libraryConnectionStatus: String? {
        guard reconnecting else { return nil }
        if let pendingCachedOpen { return "Opening \(pendingCachedOpen.title) when Plex reconnects…" }
        return "Reconnecting to Plex…"
    }

    func retryLibrary() {
        if service.status.selectedLibraryID != libraryID || libraryID.isEmpty {
            if !libraryID.isEmpty { reconnecting = true }
            restore()
        } else { browse() }
    }

    func cancel() {
        operation?.cancel()
        signInURL = nil
        linkCode = nil
        busy = false
        _ = service.cancelSearch()
    }

    private func findServers() async throws {
        servers = try await request(service.refreshServers)
        try Task.checkCancellation()
        let discovered = service.status.selectedServerID ?? ""
        if serverID != discovered {
            serverID = discovered
            libraryID = ""
            toolDriveLibraryID = ""
            libraries = []
            resetLibrary()
        }
        if serverID.isEmpty, let only = servers.onlyElement {
            try service.selectServer(id: only.id)
            serverID = only.id
        }
        if !serverID.isEmpty { try await findLibraries() }
    }

    func chooseServer(_ id: String) {
        guard !reconnecting, !id.isEmpty, id != serverID else { return }
        perform {
            try self.service.selectServer(id: id)
            self.serverID = id
            self.libraries = []
            self.libraryID = ""
            self.toolDriveLibraryID = ""
            self.resetLibrary()
            try await self.findLibraries()
        }
    }

    func chooseToolDriveLibrary(_ id: String) {
        guard videoServerReady, libraries.contains(where: { $0.id == id }) else { return }
        UserDefaults.standard.set(id, forKey: "ToolDrivePlexLibrary." + serverID)
        toolDriveLibraryID = id
    }

    private func findLibraries() async throws {
        libraries = try await request(service.refreshLibraries)
        try Task.checkCancellation()
        let archiveKey = "ToolDrivePlexLibrary." + serverID
        let savedArchiveLibrary = UserDefaults.standard.string(forKey: archiveKey)
        toolDriveLibraryID = PlexLibrary.restoredID(in: libraries, preferred: savedArchiveLibrary) ?? ""
        if savedArchiveLibrary == nil, !toolDriveLibraryID.isEmpty {
            UserDefaults.standard.set(toolDriveLibraryID, forKey: archiveKey)
        }
        let discovered = service.status.selectedLibraryID ?? ""
        if libraryID != discovered {
            libraryID = discovered
            resetLibrary()
        }
        if libraryID.isEmpty, let only = libraries.onlyElement {
            try service.selectLibrary(id: only.id)
            libraryID = only.id
        }
        loadPins()
        if reconnecting {
            reconnecting = false
            invalidateArtwork()
        }
        if !libraryID.isEmpty {
            if let selection = pendingCachedOpen {
                pendingCachedOpen = nil
                try await loadSelection(selection)
            } else {
                try await loadEntries(append: false)
            }
        } else {
            launchSnapshot = nil
            UserDefaults.standard.removeObject(forKey: Self.snapshotKey)
        }
    }

    func chooseLibrary(_ id: String) {
        guard !reconnecting, !id.isEmpty, id != libraryID else { return }
        perform {
            try self.service.selectLibrary(id: id)
            self.libraryID = id
            self.resetLibrary()
            self.loadPins()
            try await self.loadEntries(append: false)
        }
    }

    func disconnect() {
        cancel()
        do {
            try service.disconnect()
            PlexVideoSnapshot.clear()
            connected = false
            reconnecting = false
            launchSnapshot = nil
            UserDefaults.standard.removeObject(forKey: Self.snapshotKey)
            servers = []
            libraries = []
            serverID = ""
            libraryID = ""
            toolDriveLibraryID = ""
            if videoSection != nil || lastVideoSection != nil { selectVideoSection(nil) }
            resetLibrary()
        } catch { message = error.localizedDescription }
    }

    private func resetLibrary() {
        pendingCachedOpen = nil
        playlistEdit = nil
        stopCachingCovers()
        coverCacheStatus = ""
        pins = []
        listeningScope = nil
        listening = []
        selectedGroup = nil
        selectedDetail = nil
        entries = []
        tracks = []
        playingAlbum = nil
        playingTracks = []
        playingArtworkKey = nil
        playingArtwork = nil
        offset = 0
        listingQuery = ""
        refreshAfterAlbum = false
        more = false
        player.stop()
        invalidateArtwork()
    }

    private func invalidateArtwork() {
        artworkCollection = UUID()
        let canceledRequests = artworkRequests.values
        artworkRequests.removeAll()
        artwork.removeAllObjects()
        for request in canceledRequests {
            request.cancel?()
            request.completions.forEach { $0(nil) }
        }
    }

    func selectKind(_ section: MusicKind) {
        guard visibleKinds.contains(section) else { return }
        if toolDriveSelected { selectVideoSection(nil) }
        pendingCachedOpen = nil
        kind = section
        UserDefaults.standard.set(section.rawValue, forKey: Self.musicSectionKey)
        if reconnecting { entries = launchSnapshot?.listings[kind] ?? [] }
        else { browse() }
    }

    func selectVideoSection(_ section: PlexVideoKind?) {
        selectedVideoSearchResult = nil
        if section != videoSection { selectedCredit = nil }
        if let section, !visibleVideoKinds.contains(section) || serverID.isEmpty { return }
        toolDriveSelected = false
        iStreamSelected = false
        downloadsSelected = false
        lastVideoSection = section
        UserDefaults.standard.set(section?.rawValue, forKey: Self.videoSectionKey)
    }

    func selectToolDrive() {
        selectedVideoSearchResult = nil
        lastVideoSection = nil
        iStreamSelected = false
        downloadsSelected = false
        toolDriveSelected = true
        UserDefaults.standard.set(HeaderBrandSection.toolDrive.rawValue, forKey: Self.videoSectionKey)
    }

    func selectDownloads() {
        selectedVideoSearchResult = nil
        lastVideoSection = nil
        toolDriveSelected = false
        iStreamSelected = false
        downloadsSelected = true
        UserDefaults.standard.set(HeaderBrandSection.downloads.rawValue, forKey: Self.videoSectionKey)
    }

    func selectIStream() {
        selectedVideoSearchResult = nil
        selectedCredit = nil
        lastVideoSection = nil
        toolDriveSelected = false
        downloadsSelected = false
        iStreamSelected = true
        UserDefaults.standard.set(HeaderBrandSection.iStream.rawValue, forKey: Self.videoSectionKey)
    }

    var musicNavigationSelected: Bool { activeSection == .music || toolDriveSelected }

    var activeSection: HeaderBrandSection {
        if toolDriveSelected { return .toolDrive }
        if iStreamSelected { return .iStream }
        if downloadsSelected { return .downloads }
        return HeaderBrandSection(video: videoSection)
    }

    func downloadMusic(_ entry: MusicEntry, track: LiveTrack?) {
        let server = serverID
        let section = libraryID
        MediaDownloads.shared.start(title: track?.title ?? entry.title, detail: track?.artist ?? entry.artist, kind: .music) {
            let selected: [LiveTrack]
            if let track { selected = [track] }
            else {
                guard self.serverID == server, self.libraryID == section,
                      self.service.status.selectedServerID == server,
                      self.service.status.selectedLibraryID == section else {
                    throw UpdateError("Select the original Plex music library before retrying.")
                }
                selected = try await self.request { self.service.musicTracks(entry: entry, inBackground: true, completion: $0) }
            }
            return selected.map { .init(url: $0.url, title: $0.title, duration: $0.duration, format: $0.format.container) }
        }
    }

    func playDownload(_ item: OfflineMedia) {
        let tracks = item.files.enumerated().map { index, file in
            LiveTrack(number: index + 1, title: file.title, duration: file.duration,
                      url: MediaDownloads.shared.url(file, in: item), artist: item.detail)
        }
        guard !tracks.isEmpty else { return }
        let entry = MusicEntry(id: item.id.uuidString, title: item.title, artist: item.detail,
                                  year: nil, genres: [], artworkPath: nil, kind: .albums)
        let point = downloadedListening.first { $0.entry.id == entry.id }
        let position = point?.position(in: tracks, offline: true)
        playingAlbum = entry
        prepareListening(tracks, entry: entry)
        originalQueueIDs = Set(tracks.map(\.id))
        playingArtworkKey = nil
        playingArtwork = nil
        player.loadTracks(tracks, collection: item.title, startTrack: position?.index ?? 0, autoplay: true, resume: position)
    }

    func sectionName(_ section: HeaderBrandSection) -> String {
        let name = sectionNames[section.rawValue]?.trimmingCharacters(in: .whitespacesAndNewlines) ?? ""
        return name.isEmpty ? section.title : name
    }

    func customSectionName(_ section: HeaderBrandSection) -> Binding<String> {
        Binding(get: { self.sectionNames[section.rawValue] ?? "" }, set: { draft in
            self.sectionNames[section.rawValue] = String(draft.prefix(48))
            UserDefaults.standard.set(self.sectionNames, forKey: Self.sectionNamesKey)
        })
    }

    func setVisibility(_ section: MusicKind, visible: Bool) {
        let enabled = MusicKind.allCases.filter {
            $0 == section ? visible : visibleKinds.contains($0)
        }
        guard let first = enabled.first, enabled != visibleKinds else { return }
        visibleKinds = enabled
        UserDefaults.standard.set(enabled.map(\.rawValue), forKey: "VisibleMusicSections")
        if !enabled.contains(kind) { selectKind(first) }
    }

    func setVisibility(_ section: PlexVideoKind, visible: Bool) {
        let enabled = PlexVideoKind.allCases.filter {
            $0 == section ? visible : visibleVideoKinds.contains($0)
        }
        guard enabled != visibleVideoKinds else { return }
        visibleVideoKinds = enabled
        UserDefaults.standard.set(enabled.map(\.rawValue), forKey: "VisibleVideoSections")
        if let lastVideoSection, !enabled.contains(lastVideoSection) { selectVideoSection(nil) }
    }

    func browse() {
        guard !reconnecting, !libraryID.isEmpty else { return }
        refreshAfterAlbum = false
        selectedGroup = nil
        selectedDetail = nil
        tracks = []
        perform { try await self.loadEntries(append: false) }
    }

    func refreshPageSize() {
        guard !reconnecting, !libraryID.isEmpty else { return }
        if selectedDetail == nil { perform { try await self.loadEntries(append: false) } }
        else { refreshAfterAlbum = true }
    }

    func loadMore() {
        guard more, !busy else { return }
        perform { try await self.loadEntries(append: true) }
    }

    private var pinPreference: String? {
        guard !serverID.isEmpty, !libraryID.isEmpty else { return nil }
        return "PlexPins.\(serverID).\(libraryID)"
    }

    private func loadPins() {
        reloadListening()
        pins = pinPreference.flatMap(UserDefaults.standard.data(forKey:))
            .flatMap { try? JSONDecoder().decode([MusicEntry].self, from: $0) } ?? []
    }

    func isPinned(_ entry: MusicEntry) -> Bool {
        pins.contains { $0.id == entry.id && $0.kind == entry.kind }
    }

    func togglePin(_ entry: MusicEntry) {
        guard let pinPreference, entry.kind.canPin else { return }
        if isPinned(entry) {
            pins.removeAll { $0.id == entry.id && $0.kind == entry.kind }
        } else {
            pins.append(entry)
        }
        if let data = try? JSONEncoder().encode(pins) { UserDefaults.standard.set(data, forKey: pinPreference) }
    }

    func lyrics(for track: LiveTrack) async throws -> [MusicLyricLine] {
        guard let id = track.plexID else { return [] }
        let text: String? = try await request { service.musicLyrics(trackID: id, completion: $0) }
        try Task.checkCancellation()
        return text.map(MusicLyricLine.parse) ?? []
    }

    var currentTrack: LiveTrack? {
        guard let index = state.index, playingTracks.indices.contains(index) else { return nil }
        return playingTracks[index]
    }

    func open(_ entry: MusicEntry) {
        guard connected, !libraryID.isEmpty else { return }
        if reconnecting || service.status.selectedLibraryID != libraryID {
            pendingCachedOpen = entry
            if !busy {
                reconnecting = true
                restore()
            }
            return
        }
        perform { try await self.loadSelection(entry) }
    }

    private func loadSelection(_ entry: MusicEntry) async throws {
        playlistTrackMessage = nil
        if entry.kind.isGroup {
            selectedGroup = entry
            selectedDetail = nil
            try await loadEntries(append: false)
        } else {
            selectedDetail = entry
            tracks = []
            let found = try await request { self.service.musicTracks(entry: entry, completion: $0) }
            try Task.checkCancellation()
            tracks = found
        }
    }

    func closeDetail() {
        cancel()
        selectedDetail = nil
        tracks = []
        if refreshAfterAlbum {
            refreshAfterAlbum = false
            refreshPageSize()
        }
    }

    func previewAlbumTracks(_ entry: MusicEntry) async throws -> [LiveTrack] {
        guard !reconnecting, entry.kind == .albums else { return [] }
        let collection = artworkCollection
        let result = try await request { service.musicTracks(entry: entry, inBackground: true, completion: $0) }
        try Task.checkCancellation()
        guard collection == artworkCollection else { throw CancellationError() }
        return result
    }

    func play(_ entry: MusicEntry, albumTracks: [LiveTrack], at index: Int) {
        guard !reconnecting, albumTracks.indices.contains(index) else { return }
        startQueue(albumTracks, entry: entry, index: index, autoplay: true)
    }

    func playLibraryTrack(_ entry: MusicEntry) {
        guard !reconnecting, entry.kind == .tracks else { return }
        perform {
            let result = try await self.request { self.service.musicTracks(entry: entry, completion: $0) }
            try Task.checkCancellation()
            self.play(entry, albumTracks: result, at: 0)
        }
    }

    func play(at index: Int) {
        guard let album = selectedDetail, tracks.indices.contains(index) else { return }
        startQueue(tracks, entry: album, index: index, autoplay: true)
    }

    var canEditPlaylists: Bool {
        !reconnecting && !libraryID.isEmpty && service.status.selectedLibraryID == libraryID &&
            service.status.selectedServerID == serverID
    }

    func playlistTrackEditable(_ track: LiveTrack) -> Bool {
        selectedDetail?.kind == .playlists && track.playlistItemID != nil && canEditPlaylists
    }

    @discardableResult
    func changePlaylistTrack(_ id: UUID, to target: UUID? = nil) -> Bool {
        guard !savingPlaylistTrack, !busy, let playlist = selectedDetail,
              let source = tracks.firstIndex(where: { $0.id == id }), playlistTrackEditable(tracks[source]),
              let item = tracks[source].playlistItemID else { return false }
        let change: PlexService.PlaylistItemChange
        if let target {
            guard let destination = tracks.firstIndex(where: { $0.id == target }), destination != source else { return false }
            let predecessor = source < destination ? destination : destination - 1
            let after = predecessor < 0 ? nil : tracks[predecessor].playlistItemID
            guard predecessor < 0 || after != nil else { return false }
            change = .move(after: after)
        } else {
            change = .remove
        }

        let server = serverID, library = libraryID
        savingPlaylistTrack = true
        playlistTrackMessage = nil
        Task {
            defer { savingPlaylistTrack = false }
            do {
                try await service.changeMusicPlaylistItem(server: server, playlist: playlist.id, item: item, change: change)
            } catch {
                if serverID == server, libraryID == library, selectedDetail?.id == playlist.id {
                    playlistTrackMessage = error.localizedDescription
                }
                return
            }
            guard serverID == server, libraryID == library, selectedDetail?.id == playlist.id else { return }
            do {
                let updated = try await request { service.musicTracks(entry: playlist, inBackground: true, completion: $0) }
                if serverID == server, libraryID == library, selectedDetail?.id == playlist.id {
                    tracks = updated
                }
            } catch {
                if serverID == server, libraryID == library, selectedDetail?.id == playlist.id {
                    playlistTrackMessage = "Saved to Plex. Reopen this playlist to refresh its tracks."
                }
            }
        }
        return true
    }

    func editPlaylist(track: String? = nil, trackTitle: String = "") {
        guard canEditPlaylists, !savingPlaylistTrack else { return }
        playlistEdit = PlexPlaylistEdit(server: serverID, library: libraryID, track: track, trackTitle: trackTitle)
    }

    func playlistDidChange(_ edit: PlexPlaylistEdit, playlist: String?) {
        guard serverID == edit.server, libraryID == edit.library else { return }
        if let detail = selectedDetail, detail.kind == .playlists, detail.id == playlist {
            open(detail)
        } else if kind == .playlists && selectedDetail == nil {
            browse()
        }
    }

    func enqueue(_ entry: MusicEntry, track: LiveTrack? = nil, playNext: Bool) {
        guard !reconnecting else { return }
        if let track {
            insertIntoQueue([track], entry: entry, playNext: playNext)
        } else if entry == selectedDetail, !tracks.isEmpty {
            insertIntoQueue(tracks, entry: entry, playNext: playNext)
        } else if !entry.kind.isGroup, !busy {
            perform {
                let additions = try await self.request { self.service.musicTracks(entry: entry, completion: $0) }
                try Task.checkCancellation()
                self.insertIntoQueue(additions, entry: entry, playNext: playNext)
            }
        }
    }

    private func insertIntoQueue(_ additions: [LiveTrack], entry: MusicEntry, playNext: Bool) {
        guard !additions.isEmpty else { return }
        if playingTracks.isEmpty || state.status == "finished" {
            startQueue(additions, entry: entry, index: 0, autoplay: playNext)
        } else if playingTracks.count + additions.count <= PlexParser.musicPlaylistLimit {
            let copies = additions.map { $0.queuedCopy() }
            for track in copies { queueCollections[track.id] = entry }
            player.enqueue(copies, playNext: playNext)
        } else {
            message = "The playback queue can hold up to 10,000 tracks."
            return
        }
        message = playNext ? "Added to Play Next." : "Added to the queue."
    }

    var popularTrackIDs: Set<UUID> {
        guard selectedDetail?.kind == .albums else { return [] }
        let ranked = tracks.filter { $0.ratingCount > 0 }.sorted { $0.ratingCount > $1.ratingCount }
        guard let highest = ranked.first?.ratingCount else { return [] }
        return Set(ranked.prefix(min(3, max(1, tracks.count / 4)))
            .filter { Double($0.ratingCount) >= Double(highest) * 0.25 }.map(\.id))
    }

    private func startQueue(_ tracks: [LiveTrack], entry album: MusicEntry, index: Int, autoplay: Bool,
                            resume: DesktopResumePosition? = nil) {
        prepareListening(tracks, entry: album)
        playingAlbum = album
        originalQueueIDs = Set(tracks.map(\.id))
        playingArtworkKey = nil
        playingArtwork = nil
        player.loadRemoteTracks(tracks, collection: album.title, artist: album.artist, startTrack: index, autoplay: autoplay,
                                resume: resume, maximumTracks: album.kind == .playlists ? PlexParser.musicPlaylistLimit : 250)
    }

    private func refreshPlayingArtwork(at index: Int) {
        guard let album = playingAlbum, playingTracks.indices.contains(index) else { return }
        let track = playingTracks[index]
        let loadingOriginalArtwork = album.kind != .playlists && originalQueueIDs.contains(track.id)
        let path = loadingOriginalArtwork ? album.artworkPath ?? track.artworkPath : track.artworkPath
        let key = path.map { ArtworkKey(collection: artworkCollection, path: $0) }
        guard key != playingArtworkKey else { return }
        playingArtworkKey = key
        if let key, let cached = artwork.object(forKey: key.path as NSString) {
            playingArtwork = cached
            player.updateAlbumArtwork(cached)
        } else {
            playingArtwork = nil
            player.updateAlbumArtwork(nil)
            if let key {
                fetchImage(for: key) { [weak self] image in
                    guard let self, let image, self.playingArtworkKey == key else { return }
                    self.playingArtwork = image
                    self.player.updateAlbumArtwork(image)
                }
            }
        }
    }

    func artworkKey(for item: MusicEntry) -> ArtworkKey? {
        item.artworkPath.map { ArtworkKey(collection: artworkCollection, path: $0) }
    }

    func changePlaybackVolume(_ volume: Double) {
        guard volume.isFinite else { return }
        playbackVolume = min(1, max(0, volume))
        player.setPlaybackVolume(playbackVolume)
    }

    func image(for key: ArtworkKey) async -> MusicImage? {
        await withCheckedContinuation { continuation in
            fetchImage(for: key) { continuation.resume(returning: $0) }
        }
    }

    private func fetchImage(for key: ArtworkKey, completion: @escaping (MusicImage?) -> Void) {
        guard key.collection == artworkCollection else { return completion(nil) }
        let path = key.path as NSString
        if let cached = artwork.object(forKey: path) { return completion(cached) }
        if let request = artworkRequests[key] {
            request.completions.append(completion)
            return
        }
        let request = ArtworkRequest()
        request.completions.append(completion)
        artworkRequests[key] = request
        let cache = launchSnapshot?.listings.values.contains { entries in entries.contains { $0.artworkPath == key.path } } == true
        request.cancel = service.musicArtwork(path: key.path, server: serverID, library: libraryID, cache: cache) { [weak self] data in
            guard let self, let completed = self.artworkRequests.removeValue(forKey: key) else { return }
            let cover = data.flatMap(AlbumCoverCache.thumbnail).map(MusicPlatform.image)
            if let cover { self.artwork.setObject(cover, forKey: path) }
            completed.completions.forEach { $0(cover) }
        }
    }

    func updateEqualizer(_ settings: PlaybackEQSettings) {
        equalizer = settings
        player.setEqualizer(settings)
        UserDefaults.standard.set([settings.bass, settings.mid, settings.treble], forKey: "PlaybackEqualizer")
        UserDefaults.standard.set(settings.magik, forKey: "PlaybackEqualizerMagik")
    }

    func cacheLibraryArtwork() {
        guard !serverID.isEmpty, !cachingCovers else { return }
        let generation = UUID()
        cacheGeneration = generation
        cachingCovers = true
        coverCacheStatus = "Checking selected libraries…"
        cancelCoverCache = service.cacheLibraryArtwork { [weak self] message in
            guard let self, self.cacheGeneration == generation else { return }
            self.coverCacheStatus = message
        } completion: { [weak self] result in
            guard let self, self.cacheGeneration == generation else { return }
            self.cancelCoverCache = nil
            self.cachingCovers = false
            switch result {
            case let .success(message):
                self.coverCacheStatus = message
            case let .failure(error):
                self.coverCacheStatus = error.localizedDescription
            }
        }
    }

    func stopCachingCovers() {
        guard cachingCovers else { return }
        cacheGeneration = UUID()
        cancelCoverCache?()
        cancelCoverCache = nil
        cachingCovers = false
        coverCacheStatus = "Canceled. Downloaded artwork was kept."
    }

    private func loadEntries(append: Bool) async throws {
        let setting = UserDefaults.standard.string(forKey: LibraryPageSize.preferenceKey)
            .flatMap(LibraryPageSize.init(rawValue:)) ?? .standard
        var start = append ? offset : 0
        if !append {
            more = false
            listingQuery = query
            entries = selectedGroup == nil && query.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty &&
                launchSnapshot?.server == serverID && launchSnapshot?.library == libraryID
                ? launchSnapshot?.listings[kind] ?? [] : []
        }
        let group = selectedGroup
        let requestedKind: MusicKind = group == nil ? kind : .albums
        let requestedQuery = group == nil ? listingQuery.trimmingCharacters(in: .whitespacesAndNewlines) : ""
        var accumulated = append ? entries : []
        var seen = Set(accumulated.map(\.id))
        var hasMore: Bool
        repeat {
            let result = try await request {
                service.musicEntries(kind: requestedKind, query: requestedQuery, offset: start,
                                     limit: setting.batch, group: group, completion: $0)
            }
            try Task.checkCancellation()
            let unique = result.items.filter { seen.insert($0.id).inserted }
            start += result.rawCount
            hasMore = !unique.isEmpty && result.hasMore
            accumulated.append(contentsOf: unique)
        } while setting == .all && hasMore
        if group == nil, requestedQuery.isEmpty, !append {
            var snapshot = launchSnapshot.flatMap { $0.server == serverID && $0.library == libraryID ? $0 : nil }
                ?? LibrarySnapshot(server: serverID, library: libraryID, servers: servers, libraries: libraries)
            snapshot.servers = servers
            snapshot.libraries = libraries
            snapshot.listings[requestedKind] = Array(accumulated.prefix(120))
            launchSnapshot = snapshot
            if let data = try? JSONEncoder().encode(snapshot) { UserDefaults.standard.set(data, forKey: Self.snapshotKey) }
        }
        entries = accumulated
        offset = start
        more = hasMore
    }

    private func perform(_ action: @escaping @MainActor () async throws -> Void) {
        cancel()
        message = nil
        busy = true
        operation = Task {
            defer { if !Task.isCancelled { busy = false } }
            do { try await action() }
            catch {
                if !Task.isCancelled { message = error.localizedDescription }
            }
        }
    }

    private func request<T>(_ start: (@escaping (Result<T, Error>) -> Void) -> Void) async throws -> T {
        try Task.checkCancellation()
        return try await withCheckedThrowingContinuation { continuation in start { continuation.resume(with: $0) } }
    }
}

private extension Array {
    var onlyElement: Element? { count == 1 ? first : nil }
}
