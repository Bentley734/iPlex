import Foundation

struct IStreamPlexMatch: Identifiable {
    let server: String
    let section: String
    let item: PlexVideoItem
    let libraryName: String
    var id: String { [server, section, item.id].joined(separator: "|") }
}

extension Media {
    // An external provider must never receive a server's local rating key, account, title or artwork path.
    func publicStreamSelection(episode: Episode?) -> (media: Media, episode: Episode?)? {
        guard provider == "plex" else { return (self, episode) }
        guard let imdb = imdbID, IStreamPlexRow.isIMDb(imdb), ["movie", "series"].contains(type),
              (type == "series") == (episode != nil) else { return nil }
        if let episode, episode.season < 0 || episode.episode <= 0 { return nil }
        let publicMedia = Media(id: imdb, provider: "addons", type: type, title: "", imdbID: imdb)
        let publicEpisode = episode.map {
            Episode(id: "\(imdb):\($0.season):\($0.episode)", title: "", season: $0.season, episode: $0.episode)
        }
        return (publicMedia, publicEpisode)
    }
}

enum IStreamPlexQuery {
    case browse(type: String, query: String, offset: Int)
    case details(type: String, id: String, parent: String?)
    case episodes(show: String, offset: Int)

    func target(section: String) throws -> (path: String, query: [URLQueryItem], type: String, parent: String?) {
        guard PlexParser.validPlaylistID(section) else { throw SourceError.invalidResponse }
        func page(_ offset: Int) -> [URLQueryItem] {
            [.init(name: "X-Plex-Container-Start", value: String(offset)), .init(name: "X-Plex-Container-Size", value: "100")]
        }
        switch self {
        case let .browse(type, text, offset):
            guard ["movie", "series"].contains(type), offset >= 0 else { throw SourceError.invalidResponse }
            var query = page(offset)
            query.append(.init(name: "includeGuids", value: "1"))
            query.append(.init(name: "sort", value: "titleSort:asc"))
            query.append(.init(name: "type", value: type == "movie" ? "1" : "2"))
            let name = text.trimmingCharacters(in: .whitespacesAndNewlines)
            if !name.isEmpty { query.append(.init(name: "title", value: String(name.prefix(400)))) }
            return ("/library/sections/\(section)/all", query, type == "movie" ? "movie" : "show", nil)
        case let .details(type, key, parent):
            guard PlexParser.validPlaylistID(key), ["movie", "series", "episode"].contains(type),
                  parent.map(PlexParser.validPlaylistID) != false else { throw SourceError.invalidResponse }
            return ("/library/metadata/" + key, [.init(name: "includeGuids", value: "1")],
                    type == "series" ? "show" : type, parent)
        case let .episodes(show, offset):
            guard PlexParser.validPlaylistID(show), offset >= 0 else { throw SourceError.invalidResponse }
            return ("/library/metadata/\(show)/allLeaves", page(offset), "episode", show)
        }
    }
}

struct IStreamPlexPage {
    let rows: [IStreamPlexRow]
    let count: Int
    let total: Int?
}

struct IStreamPlexRow {
    let item: PlexVideoItem
    let originalTitle: String?
    let year: Int?
    let backdrop: String?
    let imdb: String?
    let tmdb: Int?

    static func isIMDb(_ value: String) -> Bool {
        value.range(of: #"^tt[0-9]{7,12}\z"#, options: .regularExpression) != nil
    }

    init?(item: PlexVideoItem, originalTitle: String?, year: Int?, backdrop: String?, guids: [String]) {
        var movies = Set<Int>()
        var titles = Set<String>()
        for guid in guids {
            let parts = guid.components(separatedBy: "://")
            guard parts.count == 2, let value = parts[1].split(separator: "?").first.map(String.init) else { continue }
            switch parts[0] {
            case "imdb", "com.plexapp.agents.imdb":
                if Self.isIMDb(value) { titles.insert(value) }
            case "tmdb", "com.plexapp.agents.themoviedb":
                if let id = Int(value), id > 0 { movies.insert(id) }
            default: break
            }
        }
        guard movies.count <= 1, titles.count <= 1 else { return nil }
        self.item = item
        self.originalTitle = originalTitle
        self.year = year
        self.backdrop = backdrop
        imdb = titles.first
        tmdb = movies.first
    }

    func media(server: String, section: String, scope: String) -> Media {
        Media(id: item.id, provider: "plex", type: item.type == "show" ? "series" : "movie", title: item.title,
              summary: item.summary, year: year.map(String.init) ?? "", tmdbID: tmdb, imdbID: imdb,
              plexServer: server, plexSection: section, plexScope: scope, plexThumb: item.thumb,
              plexBackdrop: backdrop, originalTitle: originalTitle)
    }

    var episode: Episode? {
        guard item.type == "episode", let season = item.seasonNumber, let number = item.episodeNumber,
              season >= 0, number > 0 else { return nil }
        return Episode(id: item.id, title: item.title, season: season, episode: number)
    }
}

// Anime catalogs often give a season its own title and count its episodes from one.
private struct IStreamPlexSearch {
    let media: Media
    let queries: [String]
    let names: Set<String>
    let season: Int?
    let year: Int?
    let imdb: String?

    static func normalized(_ title: String) -> String {
        title.decomposedStringWithCompatibilityMapping.lowercased()
            .replacingOccurrences(of: #"([a-z])\p{Mn}+"#, with: "$1", options: .regularExpression)
            .replacingOccurrences(of: "&", with: " and ")
            .replacingOccurrences(of: #"['’]"#, with: "", options: .regularExpression)
            .replacingOccurrences(of: #"[^\p{L}\p{M}\p{Nd}]+"#, with: " ", options: .regularExpression)
            .trimmingCharacters(in: .whitespacesAndNewlines)
    }

    static func splitSeason(_ name: String) -> (String, Int)? {
        let pattern = #"(?:\s+|\s*[:\-–]\s*)(?:season\s+[1-9][0-9]?|[1-9][0-9]?(?:st|nd|rd|th)\s+season)$"#
        guard let suffix = name.range(of: pattern, options: [.regularExpression, .caseInsensitive]),
              let number = Int(name[suffix].filter(\.isNumber)) else { return nil }
        return (String(name[..<suffix.lowerBound]).trimmingCharacters(in: .whitespacesAndNewlines), number)
    }

    init?(_ media: Media) {
        self.media = media
        let titles = [Optional(media.title), media.originalTitle, media.animeSearchTitle].compactMap { $0 }
            .map { $0.trimmingCharacters(in: .whitespacesAndNewlines) }
        let marked = media.provider == "anime" && media.type == "series" ? titles.compactMap(Self.splitSeason) : []
        let seasons = Set(marked.map { $0.1 })
        guard seasons.count <= 1 else { return nil }
        season = seasons.first
        var seen = Set<String>()
        queries = (titles + marked.map { $0.0 }).filter { !$0.isEmpty && seen.insert($0.lowercased()).inserted }
        names = Set(queries.map(Self.normalized).filter { !$0.isEmpty })
        let release = media.year.trimmingCharacters(in: .whitespacesAndNewlines)
        year = release.range(of: #"^[12][0-9]{3}(?:\D|$)"#, options: .regularExpression) == nil ? nil : Int(release.prefix(4))
        imdb = [media.imdbID, Optional(media.id)].compactMap { $0 }.first(where: IStreamPlexRow.isIMDb)
    }

    // Reject conflicting IDs even if the names and dates agree. Only an exact public ID outranks a title match.
    func rank(_ row: IStreamPlexRow) -> Int {
        guard row.item.type == (media.type == "series" ? "show" : "movie") else { return 0 }
        var exact = false
        if let imdb, let id = row.imdb {
            guard id == imdb else { return 0 }
            exact = true
        }
        if let tmdb = media.tmdbID, tmdb > 0, let id = row.tmdb {
            guard id == tmdb else { return 0 }
            exact = true
        }
        if exact { return 2 }
        guard let year, let candidateYear = row.year, candidateYear > 0,
              candidateYear == year || ((season ?? 0) > 1 && candidateYear < year),
              [Optional(row.item.title), row.originalTitle].compactMap({ $0 }).contains(where: { names.contains(Self.normalized($0)) })
        else { return 0 }
        return 1
    }

    func episode(_ selected: Episode, in show: IStreamPlexRow, rows: [IStreamPlexRow]) -> PlexVideoItem? {
        var target = selected.season
        if let season {
            guard target == 1 || target == season else { return nil }
            let labels = [Optional(show.item.title), show.originalTitle].compactMap { $0 }.compactMap(Self.splitSeason)
            guard labels.allSatisfy({ $0.1 == season }) else { return nil }
            let separate = !labels.isEmpty && year != nil && show.year == year
            if !separate || rows.contains(where: { $0.item.seasonNumber == season }) { target = season }
        }
        let series = rows.filter { $0.item.seasonNumber == target }
        let matches = series.filter { $0.item.episodeNumber == selected.episode }
        guard matches.count == 1, let match = matches.first else { return nil }
        if season != nil, rank(show) == 1 {
            let premieres = Set(series.filter { $0.item.episodeNumber == 1 }.compactMap(\.year))
            guard premieres.count <= 1, (premieres.first ?? match.year ?? show.year) == year else { return nil }
        }
        return match.item
    }
}

extension PlexService {
    private func streamSections(server: String, type: String, scope: String) async throws -> [PlexLibrary] {
        guard !scope.isEmpty, ["movie", "series"].contains(type), status.selectedServerID == server else {
            throw PlexServiceError("Select a Plex server in iPlex Settings.")
        }
        let kind: PlexVideoKind = type == "movie" ? .movies : .television
        let libraries = try await videoLibraries(server: server, kind: kind)
        guard scope == videoWatchScope, status.selectedServerID == server else { throw PlexServiceError.canceled }
        guard let first = kind.selectedLibrary(from: libraries, server: server) else { return [] }
        return [first] + libraries.filter { $0.id != first.id }
    }

    private func streamEpisodes(server: String, section: String, scope: String, show: String) async throws -> [IStreamPlexRow] {
        var offset = 0
        var result = [IStreamPlexRow]()
        var seen = Set<String>()
        while offset < 20_000 {
            try Task.checkCancellation()
            let page = try await iStreamPage(server: server, scope: scope, section: section,
                                             request: .episodes(show: show, offset: offset))
            let fresh = page.rows.filter { $0.episode != nil && seen.insert($0.item.id).inserted }
            result.append(contentsOf: fresh)
            offset += page.count
            if fresh.isEmpty || page.count == 0 || (page.total.map { offset >= $0 } ?? (page.count < 100)) { break }
        }
        return result
    }

    func streamCatalog(server: String, type: String, query: String, offset: Int) async throws -> [Media] {
        let scope = videoWatchScope
        let sections = try await streamSections(server: server, type: type, scope: scope)
        guard let section = sections.first else { return [] }
        let request = IStreamPlexQuery.browse(type: type, query: query, offset: offset)
        let page = try await iStreamPage(server: server, scope: scope, section: section.id, request: request)
        return page.rows.prefix(100).map { $0.media(server: server, section: section.id, scope: scope) }
    }

    func streamDetails(server: String, media: Media) async throws -> Media {
        let scope = videoWatchScope
        guard media.provider == "plex", media.plexScope == scope, media.plexServer == server,
              let section = media.plexSection, ["movie", "series"].contains(media.type) else {
            throw PlexServiceError("Select this title’s Plex account and server in iPlex Settings.")
        }
        let request = IStreamPlexQuery.details(type: media.type, id: media.id, parent: nil)
        let page = try await iStreamPage(server: server, scope: scope, section: section, request: request)
        guard let row = page.rows.first(where: { $0.item.id == media.id }) else {
            throw PlexServiceError("This Plex title is unavailable.")
        }
        var result = row.media(server: server, section: section, scope: scope)
        if media.type == "series" {
            let rows = try await streamEpisodes(server: server, section: section, scope: scope, show: media.id)
            result.episodes = rows.compactMap(\.episode).sorted {
                ($0.season == 0 ? Int.max : $0.season, $0.episode) < ($1.season == 0 ? Int.max : $1.season, $1.episode)
            }
        }
        return result
    }

    func streamMatches(server: String, media: Media, episode: Episode?) async throws -> [IStreamPlexMatch] {
        guard (media.type == "series") == (episode != nil) else { return [] }
        let scope = videoWatchScope
        let sections = try await streamSections(server: server, type: media.type, scope: scope)
        if media.provider == "plex" {
            guard media.plexServer == server, media.plexScope == scope,
                  let section = sections.first(where: { $0.id == media.plexSection }) else { return [] }
            let key = episode?.id ?? media.id
            let request = IStreamPlexQuery.details(type: episode == nil ? "movie" : "episode", id: key,
                                                   parent: episode == nil ? nil : media.id)
            let page = try await iStreamPage(server: server, scope: scope, section: section.id, request: request)
            guard let row = page.rows.first(where: { $0.item.id == key }) else { return [] }
            if let episode, row.item.seasonNumber != episode.season || row.item.episodeNumber != episode.episode { return [] }
            return [IStreamPlexMatch(server: server, section: section.id, item: row.item, libraryName: section.name)]
        }

        guard let search = IStreamPlexSearch(media) else { return [] }
        typealias Candidate = (index: Int, rank: Int, row: IStreamPlexRow)
        let candidates = await withTaskGroup(of: [Candidate].self, returning: [Candidate].self) { group in
            for (index, section) in sections.enumerated() {
                group.addTask {
                    var found = [Candidate]()
                    var seen = Set<String>()
                    for query in search.queries {
                        if Task.isCancelled { return [] }
                        let request = IStreamPlexQuery.browse(type: media.type, query: query, offset: 0)
                        guard let page = try? await self.iStreamPage(server: server, scope: scope, section: section.id,
                                                                     request: request) else { continue }
                        for row in page.rows where seen.insert(row.item.id).inserted {
                            let rank = search.rank(row)
                            if rank > 0 { found.append((index, rank, row)) }
                        }
                    }
                    return found
                }
            }
            var all = [Candidate]()
            for await results in group { all.append(contentsOf: results) }
            return all.sorted { $0.index < $1.index }
        }
        try Task.checkCancellation()
        guard videoWatchScope == scope, status.selectedServerID == server,
              let best = candidates.map({ $0.rank }).max() else { return [] }
        let eligible = candidates.filter { $0.rank == best }
        guard best == 2 || eligible.count == 1,
              Set(eligible.compactMap { $0.row.imdb }).count <= 1,
              Set(eligible.compactMap { $0.row.tmdb }).count <= 1 else { return [] }
        var matches = [IStreamPlexMatch]()
        for candidate in eligible {
            let section = sections[candidate.index]
            var item = candidate.row.item
            if let episode {
                let rows = try await streamEpisodes(server: server, section: section.id, scope: scope, show: item.id)
                guard let next = search.episode(episode, in: candidate.row, rows: rows) else { continue }
                item = next
            }
            matches.append(IStreamPlexMatch(server: server, section: section.id, item: item, libraryName: section.name))
        }
        return matches
    }
}
