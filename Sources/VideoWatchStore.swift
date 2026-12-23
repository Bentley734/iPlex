import Foundation
#if !os(tvOS)
import SQLite3
#endif

enum VideoWatchAction: String, Codable { case playing, paused, stopped, watched, unwatched, dismiss }

struct VideoWatchRecord: Codable {
    let server: String
    let library: String
    var item: PlexVideoItem
    let seconds: Double
    let watched: Bool
    let updatedAt: Double
    var explicitlyUnwatched: Bool? = nil
    var pending: VideoWatchAction? = nil
    var confirmed: Bool? = nil

    var canResume: Bool { seconds >= 5 && !watched }
}

@MainActor
final class VideoWatchStore {
    static let shared = VideoWatchStore()
    private let encoder = JSONEncoder()
    private let decoder = JSONDecoder()
    #if os(tvOS)
    private let defaultsKey = "VideoWatchState.v1"
    #else
    private var database: OpaquePointer?
    #endif

    private init() {
        #if !os(tvOS)
        let folder = URL.applicationSupportDirectory.appending(path: "iPlex", directoryHint: .isDirectory)
        guard (try? FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)) != nil else { return }
        let path = folder.appending(path: "VideoLibrary.sqlite").path
        var handle: OpaquePointer?
        if sqlite3_open(path, &handle) != SQLITE_OK { sqlite3_close(handle); return }
        sqlite3_busy_timeout(handle, 1_000)
        let schema = """
            CREATE TABLE IF NOT EXISTS watch_state (
                server_id TEXT NOT NULL, library_id TEXT NOT NULL, item_id TEXT NOT NULL,
                updated_at REAL NOT NULL, watched INTEGER NOT NULL, payload BLOB NOT NULL,
                PRIMARY KEY(server_id, library_id, item_id)
            );
            CREATE INDEX IF NOT EXISTS watch_recent
                ON watch_state(server_id, library_id, watched, updated_at DESC);
            """
        guard sqlite3_exec(handle, schema, nil, nil, nil) == SQLITE_OK else { sqlite3_close(handle); return }
        // Upgrade existing local records in place. Already-upgraded databases keep their pending changes.
        sqlite3_exec(handle, "ALTER TABLE watch_state ADD COLUMN pending INTEGER NOT NULL DEFAULT 0", nil, nil, nil)
        database = handle
        #endif
    }

    func recent(server: String, library: String) -> [VideoWatchRecord] {
        #if os(tvOS)
        records().filter { $0.server == server && $0.library == library && $0.canResume }.prefix(24).map { $0 }
        #else
        query("""
            SELECT payload FROM watch_state WHERE server_id = ? AND library_id = ? AND watched = 0
            ORDER BY updated_at DESC LIMIT 24
            """, [server, library]).filter(\.canResume)
        #endif
    }

    func watchedIDs(server: String, library: String) -> Set<String> {
        #if os(tvOS)
        Set(records().filter { $0.server == server && $0.library == library && $0.watched }.map { $0.item.id })
        #else
        var result = Set<String>()
        withStatement("SELECT item_id FROM watch_state WHERE server_id = ? AND library_id = ? AND watched = 1",
                      [server, library]) { statement in
            while sqlite3_step(statement) == SQLITE_ROW {
                if let value = sqlite3_column_text(statement, 0) { result.insert(String(cString: value)) }
            }
        }
        return result
        #endif
    }

    func record(server: String, library: String, id: String) -> VideoWatchRecord? {
        #if os(tvOS)
        records().first { $0.server == server && $0.library == library && $0.item.id == id }
        #else
        query("SELECT payload FROM watch_state WHERE server_id = ? AND library_id = ? AND item_id = ?",
              [server, library, id]).first
        #endif
    }

    private var senders = Set<[String]>()

    private func snapshot(_ item: PlexVideoItem) -> PlexVideoItem {
        var value = PlexVideoItem(id: item.id, type: item.type, title: String(item.title.prefix(200)),
                                  subtitle: String(item.subtitle.prefix(120)), summary: "", thumb: item.thumb)
        value.duration = item.duration
        value.seriesTitle = item.seriesTitle.map { String($0.prefix(160)) }
        value.seasonNumber = item.seasonNumber
        value.episodeNumber = item.episodeNumber
        return value
    }

    func report(service: PlexService, server: String, library: String, item: PlexVideoItem, seconds: Double,
                action: VideoWatchAction) {
        let scope = service.videoWatchScope
        guard !scope.isEmpty, item.type == "movie" || item.type == "episode",
              PlexParser.validPlaylistID(library), PlexParser.validPlaylistID(item.id),
              seconds.isFinite, seconds >= 0, seconds <= 2_592_000 else { return }
        let playback = action == .playing || action == .paused || action == .stopped
        if playback && seconds < 5 { return }
        let scoped = scope + ":" + server
        var value = VideoWatchRecord(server: scoped, library: library, item: snapshot(item),
                                     seconds: playback ? seconds : 0, watched: action == .watched,
                                     updatedAt: Date.now.timeIntervalSince1970)
        value.explicitlyUnwatched = action == .unwatched || action == .dismiss ? true : nil
        value.pending = action
        persist(value)
        send(service: service, server: server, scope: scope, value: value, delayed: false)
    }

    // Coalesce seeks and serialize writes for each title. A delayed write must not replace a newer
    // position recorded from a different device, or leak into a later sign-in on the same server.
    private func send(service: PlexService, server: String, scope: String, value: VideoWatchRecord, delayed: Bool) {
        let key = [value.server, value.library, value.item.id]
        guard service.status.selectedServerID == server, senders.insert(key).inserted else { return }
        Task { @MainActor in
            defer { senders.remove(key) }
            var retrying = delayed
            var validated = false
            while service.videoWatchScope == scope, service.status.selectedServerID == server,
                  var next = record(server: value.server, library: value.library, id: value.item.id),
                  var action = next.pending {
                do {
                    if !validated {
                        let items = try await service.videoProgressItems(server: server, section: next.library,
                                                                        type: next.item.type, ids: [next.item.id])
                        guard let remote = items.first, service.videoWatchScope == scope else { return }
                        validated = true
                        guard record(server: next.server, library: next.library, id: next.item.id)?.updatedAt == next.updatedAt
                            else { retrying = false; continue }
                        if retrying, Double(remote.lastViewedAt ?? 0) > next.updatedAt {
                            reconcile(remote, server: next.server, library: next.library, replacePending: true)
                            return
                        }
                        if next.item.duration == nil { next.item.duration = remote.duration }
                    }
                    if retrying && (action == .playing || action == .paused) { action = .stopped }
                    try await service.reportVideoWatch(server: server, scope: scope, record: next, action: action)
                    guard service.videoWatchScope == scope else { return }
                    if record(server: next.server, library: next.library, id: next.item.id)?.updatedAt == next.updatedAt {
                        next.pending = nil
                        next.confirmed = true
                        persist(next)
                        return
                    }
                    retrying = false
                } catch { return } // Persisted with the resume record for the next connection.
            }
        }
    }

    func refresh(service: PlexService, server: String, library: String, type: String) async {
        let scope = service.videoWatchScope
        guard !scope.isEmpty, !library.isEmpty else { return }
        let scoped = scope + ":" + server
        #if os(tvOS)
        let pending = records().filter { $0.server == scoped && $0.library == library && $0.pending != nil }
        #else
        let pending = query("SELECT payload FROM watch_state WHERE server_id = ? AND library_id = ? AND pending = 1 LIMIT 24",
                            [scoped, library])
        #endif
        for row in pending {
            send(service: service, server: server, scope: scope, value: row, delayed: true)
        }
        do {
            let remote = try await service.videoProgressItems(server: server, section: library, type: type)
            guard !Task.isCancelled, service.videoWatchScope == scope, service.status.selectedServerID == server else { return }
            for item in remote.prefix(100) { reconcile(item, server: scoped, library: library) }
            // A missing row might have completed elsewhere, or the Plex listing might simply be truncated.
            let seen = Set(remote.map(\.id))
            let missing = recent(server: scoped, library: library).filter {
                $0.item.type == type && $0.pending == nil && !seen.contains($0.item.id)
            }.map(\.item.id)
            guard !missing.isEmpty else { return }
            let details = try await service.videoProgressItems(server: server, section: library, type: type, ids: missing)
            guard !Task.isCancelled, service.videoWatchScope == scope, service.status.selectedServerID == server else { return }
            for item in details { reconcile(item, server: scoped, library: library) }
        } catch { /* Local progress remains usable while Plex is unavailable. */ }
    }

    func reconcile(_ item: PlexVideoItem, server: String, library: String, replacePending: Bool = false) {
        guard item.type == "movie" || item.type == "episode" else { return }
        let saved = record(server: server, library: library, id: item.id)
        let viewed = Double(item.lastViewedAt ?? 0)
        let position = item.resumeOffset ?? 0
        let watched = position == 0 && (item.played == true || (item.viewOffset ?? 0) >= (item.duration ?? .infinity))
        if let saved {
            if !replacePending && saved.pending != nil { return }
            let reset = saved.confirmed == true && (saved.canResume || saved.watched) &&
                viewed == 0 && position == 0 && !watched
            if !reset && viewed <= floor(saved.updatedAt) { return }
        } else if position == 0 { return }
        var value = VideoWatchRecord(server: server, library: library, item: snapshot(item), seconds: position,
                                     watched: watched, updatedAt: viewed == 0 ? saved?.updatedAt ?? 0 : viewed)
        value.explicitlyUnwatched = !watched && position == 0 ? true : nil
        value.confirmed = true
        persist(value)
    }

    private func persist(_ value: VideoWatchRecord) {
        #if os(tvOS)
        let old = records().filter { $0.server != value.server || $0.library != value.library || $0.item.id != value.item.id }
        save(([value] + old).sorted { $0.updatedAt > $1.updatedAt })
        #else
        guard let payload = try? encoder.encode(value) else { return }
        let sql = "INSERT OR REPLACE INTO watch_state (server_id, library_id, item_id, updated_at, watched, payload, pending) VALUES (?, ?, ?, ?, ?, ?, ?)"
        withStatement(sql, [value.server, value.library, value.item.id]) { statement in
            sqlite3_bind_double(statement, 4, value.updatedAt)
            sqlite3_bind_int(statement, 5, value.watched ? 1 : value.explicitlyUnwatched == true ? -1 : 0)
            _ = payload.withUnsafeBytes { sqlite3_bind_blob(statement, 6, $0.baseAddress, Int32($0.count), Self.transient) }
            sqlite3_bind_int(statement, 7, value.pending == nil ? 0 : 1)
            sqlite3_step(statement)
        }
        #endif
    }

    #if os(tvOS)
    private func records() -> [VideoWatchRecord] {
        guard let data = UserDefaults.standard.data(forKey: defaultsKey) else { return [] }
        return (try? decoder.decode([VideoWatchRecord].self, from: data)) ?? []
    }

    private func save(_ values: [VideoWatchRecord]) {
        var kept = Array(values.prefix(100))
        while let bytes = try? encoder.encode(kept) {
            if bytes.count <= 48_000 {
                UserDefaults.standard.set(bytes, forKey: defaultsKey)
                return
            }
            kept.removeLast()
        }
    }
    #else
    private static let transient = unsafeBitCast(-1, to: sqlite3_destructor_type.self)

    private func withStatement(_ sql: String, _ parameters: [String], perform: (OpaquePointer) -> Void) {
        guard let database else { return }
        var statement: OpaquePointer?
        guard sqlite3_prepare_v2(database, sql, -1, &statement, nil) == SQLITE_OK, let statement else { return }
        defer { sqlite3_finalize(statement) }
        for (offset, value) in parameters.enumerated() {
            sqlite3_bind_text(statement, Int32(offset + 1), value, -1, Self.transient)
        }
        perform(statement)
    }

    private func query(_ sql: String, _ parameters: [String]) -> [VideoWatchRecord] {
        var result = [VideoWatchRecord]()
        withStatement(sql, parameters) { statement in
            while sqlite3_step(statement) == SQLITE_ROW {
                guard let bytes = sqlite3_column_blob(statement, 0) else { continue }
                let data = Data(bytes: bytes, count: Int(sqlite3_column_bytes(statement, 0)))
                if let decoded = try? decoder.decode(VideoWatchRecord.self, from: data) { result.append(decoded) }
            }
        }
        return result
    }
    #endif
}
