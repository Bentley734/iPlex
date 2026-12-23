import Foundation

/// The recording and track are resolved again on play. File paths, stream URLs,
/// Plex credentials and transient search result IDs never enter the saved list.
final class ArchiveListening {
    struct PlexScope: Codable, Equatable {
        let login: String
        let server: String
        let library: String
    }

    enum Source: Codable, Equatable {
        case archive(show: Int, source: Int)
        case library(Int)
        case album(String)
        case plex(PlexScope, date: String, version: Int)

        var scope: PlexScope? {
            if case .plex(let scope, _, _) = self { return scope }
            return nil
        }

        var label: String {
            switch self {
            case .archive: return "Tool Drive"
            case .library: return "Saved"
            case .album: return "Live Album"
            case .plex: return "Plex"
            }
        }
    }

    struct Point: Codable {
        let id: UUID
        let source: Source
        let title: String
        let position: DesktopResumePosition
        let duration: Double
        let count: Int
        let showID: Int?
        let allowUnversionedAlbum: Bool

        var summary: [String: Any] {
            var row: [String: Any] = ["id": id.uuidString, "title": title, "source": source.label,
                "index": position.index, "track": position.title, "seconds": position.seconds]
            if duration > 0 && count > position.index {
                row["progress"] = (Double(position.index) + min(1, position.seconds / duration)) / Double(count)
            }
            return row
        }
    }

    private let defaults: UserDefaults
    private let key = "toolDrive.continueListening.v1"
    private var points = [Point]()
    private var active: Source?
    private var title = ""
    private(set) var showID: Int?
    private var allowUnversionedAlbum = false
    private var played = false
    private var dismissed = false
    private var lastWrite: TimeInterval?

    init(defaults: UserDefaults = .standard) {
        self.defaults = defaults
        if let data = defaults.data(forKey: key) {
            points = (try? PropertyListDecoder().decode([Point].self, from: data)) ?? []
        } else if let old = defaults.dictionary(forKey: "resumeShow"), let point = Self.legacy(old) {
            points = [point]
            persist()
        }
    }

    // A legacy Plex point has no login or server identifier. Never attach it to a new account.
    private static func legacy(_ old: [String: Any]) -> Point? {
        guard old["channel"] as? String == "player", let request = old["request"] as? [String: Any],
              let index = old["trackIndex"] as? Int, (0..<500).contains(index),
              let track = old["trackTitle"] as? String, safe(track),
              let seconds = (old["seconds"] as? NSNumber)?.doubleValue, (0...86_400).contains(seconds) else { return nil }
        let source: Source
        let showID = request["showId"] as? Int
        if request["action"] as? String == "load", let showID, showID > 0,
           let id = request["sourceId"] as? Int, id > 0 {
            source = .archive(show: showID, source: id)
        } else if request["action"] as? String == "playLibrary",
                  let id = request["itemId"] as? Int ?? (request["itemId"] as? String).flatMap(Int.init), id != 0 {
            source = .library(id)
        } else { return nil }
        let position = DesktopResumePosition(index: index, title: track, seconds: seconds,
                                             completedTracks: min(index, max(0, old["completedTracks"] as? Int ?? 0)))
        let title = old["title"] as? String ?? ""
        return Point(id: UUID(), source: source, title: safe(title) ? title : track, position: position,
                     duration: 0, count: 0, showID: showID, allowUnversionedAlbum: false)
    }

    private static func safe(_ text: String) -> Bool {
        !text.isEmpty && text.utf8.count <= 2048 && !text.contains("://") &&
            !text.localizedCaseInsensitiveContains("X-Plex-Token") && !text.hasPrefix("/")
    }

    func visible(in scope: PlexScope?) -> [Point] {
        Array(points.lazy.filter { $0.source.scope == nil || $0.source.scope == scope }.prefix(12))
    }

    private func persist() {
        if let data = try? PropertyListEncoder().encode(points) {
            defaults.set(data, forKey: key)
            defaults.removeObject(forKey: "resumeShow")
        }
    }

    func begin(_ source: Source?, title: String = "", showID: Int? = nil, allowUnversionedAlbum: Bool = false) {
        active = source
        self.title = title
        self.showID = showID
        self.allowUnversionedAlbum = allowUnversionedAlbum
        played = false
        dismissed = false
        lastWrite = nil
    }

    @discardableResult
    func remove(_ source: Source, dismiss: Bool = true) -> Bool {
        if dismiss && source == active { dismissed = true }
        guard let index = points.firstIndex(where: { $0.source == source }) else { return false }
        points.remove(at: index)
        persist()
        return true
    }

    /// Only the native player's events can start or advance an entry. A failed
    /// selection must never associate the old player's progress with a new show.
    func update(_ state: [String: Any], checkpoint: Bool = false) -> Bool {
        guard let active, !dismissed, let status = state["status"] as? String else { return false }
        if status == "finished" {
            played = false
            lastWrite = nil
            return remove(active, dismiss: false)
        }
        if status == "playing" { played = true }
        guard played, status == "playing" || status == "paused",
              let seconds = state["elapsed"] as? Double, (0...86_400).contains(seconds),
              let index = state["trackIndex"] as? Int, let count = state["trackCount"] as? Int,
              index >= 0, index < count, let track = state["title"] as? String,
              seconds >= 5 || lastWrite != nil else { return false }
        let now = ProcessInfo.processInfo.systemUptime
        let previous = points.first { $0.source == active }
        if let previous, previous.position.index == index {
            if previous.position.seconds == seconds { return false }
            if status == "playing", !checkpoint, let lastWrite, now - lastWrite < 5 { return false }
        }
        guard Self.safe(track) else { return false }
        let duration = state["duration"] as? Double ?? 0
        let position = DesktopResumePosition(index: index, title: track, seconds: seconds,
            completedTracks: min(index, max(0, state["completedTracks"] as? Int ?? 0)),
            trackNumber: state["trackNumber"] as? Int)
        let point = Point(id: previous?.id ?? UUID(), source: active, title: Self.safe(title) ? title : track,
            position: position, duration: duration.isFinite ? duration : 0, count: count,
            showID: showID, allowUnversionedAlbum: allowUnversionedAlbum)
        lastWrite = now
        points.removeAll { $0.source == active }
        points.insert(point, at: 0)
        // Keep space for local recordings even when switching between Plex libraries.
        var sameScope = 0
        points.removeAll { item in
            guard item.source.scope == active.scope else { return false }
            sameScope += 1
            return sameScope > 12
        }
        if points.count > 48 { points.removeLast() }
        persist()
        return true
    }
}
