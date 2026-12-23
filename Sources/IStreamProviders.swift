// Catalog and stream clients adapted from Bentley734/iStream 0.2.15 (ffd5c2c).

// Account access and Plex playback are handled exclusively by iPlex.

import Foundation
#if canImport(FoundationNetworking)
import FoundationNetworking
#endif

// MARK: - Media

struct Media: Codable, Identifiable, Hashable, Sendable {
    let id: String
    let provider: String
    let type: String
    let title: String
    var poster: URL?
    var summary: String = ""
    var year: String = ""
    var episodes: [Episode] = []
    var tmdbID: Int? = nil
    var imdbID: String? = nil
    var backdrop: URL? = nil
    var animeSearchTitle: String? = nil
    var animeOriginalLanguage: String? = nil
    var plexServer: String? = nil
    var plexSection: String? = nil
    var plexScope: String? = nil
    var plexThumb: String? = nil
    var plexBackdrop: String? = nil
    var originalTitle: String? = nil
    var key: String {
        if provider == "plex" {
            return [provider, plexScope ?? "", plexServer ?? "", plexSection ?? "", type, id].joined(separator: "|")
        }
        return "\(provider)|\(type)|\(id)"
    }
}
struct Episode: Codable, Identifiable, Hashable, Sendable {
    let id: String
    let title: String
    let season: Int
    let episode: Int
}
struct IStreamSource: Identifiable, Hashable, Sendable {
    let id: String
    let name: String
    let detail: String
    let url: URL
    var priority: Int = 0
    var audioLanguages: [String] = []
    var referer: URL? = nil
    var fileExtension: String? = nil

    var downloadableExtension: String? {
        guard url.scheme == "https", url.host != nil, url.user == nil, url.password == nil else { return nil }
        let ext = (fileExtension ?? url.pathExtension).lowercased()
        return ["mp4", "m4v", "mov", "mkv", "webm", "avi", "mpg", "mpeg"].contains(ext) ? ext : nil
    }
}
struct Addon: Codable, Identifiable, Hashable, Sendable {
    let id: String
    let name: String
    let manifest: URL
    let types: [String]
    let prefixes: [String]?
    var enabled: Bool = true
    var supportsStreams: Bool
}
struct StreamReport: Sendable {
    var streams: [IStreamSource] = []
    var messages: [String] = []
}
enum SourceError: LocalizedError {
    case invalidURL, http(Int), invalidResponse, incompatibleAddon
    var errorDescription: String? {
        switch self {
        case .invalidURL: "Enter a valid HTTPS manifest URL."
        case .http(let status): "The source returned HTTP \(status). Try again later."
        case .invalidResponse: "The source returned an unexpected response."
        case .incompatibleAddon: "This add-on does not offer movie or series streams."
        }
    }
}

protocol MediaProvider: Sendable {
    func catalog(type: String, query: String) async throws -> [Media]
    func details(_ media: Media) async throws -> Media
    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport
}

struct HTTPClient: Sendable {
    var session: URLSession = .shared
    func json(_ url: URL) async throws -> [String: Any] {
        try await json(URLRequest(url: url))
    }
    func json(_ input: URLRequest, timeout: TimeInterval = 25) async throws -> [String: Any] {
        let data = try await data(input, timeout: timeout)
        guard let object = try JSONSerialization.jsonObject(with: data) as? [String: Any] else { throw SourceError.invalidResponse }
        return object
    }
    func data(_ input: URLRequest, timeout: TimeInterval) async throws -> Data {
        var request = input
        request.timeoutInterval = timeout
        request.setValue("iPlex-iStream/0.2.15", forHTTPHeaderField: "User-Agent")
        let (data, response) = try await session.data(for: request)
        guard let response = response as? HTTPURLResponse else { throw SourceError.invalidResponse }
        guard (200..<300).contains(response.statusCode) else { throw SourceError.http(response.statusCode) }
        return data
    }
    static func endpoint(_ root: URL, _ components: [String]) -> URL {
        components.reduce(root) { $0.appendingPathComponent($1) }
    }
}

struct AddonProvider: MediaProvider {
    var http = HTTPClient()
    var addons: [Addon]
    let metadata = URL(string: "https://v3-cinemeta.strem.io")!

    static func manifestURL(_ input: String) throws -> URL {
        let normalized = input.trimmingCharacters(in: .whitespacesAndNewlines)
            .replacingOccurrences(of: "stremio://", with: "https://")
        guard let url = URL(string: normalized), url.scheme == "https", url.host != nil,
              url.user == nil, url.password == nil, url.query == nil, url.fragment == nil,
              url.lastPathComponent == "manifest.json" else { throw SourceError.invalidURL }
        return url
    }
    func install(_ input: String) async throws -> Addon {
        let url = try Self.manifestURL(input)
        let json = try await http.json(url)
        guard let id = json["id"] as? String, let name = json["name"] as? String,
              let types = json["types"] as? [String] else { throw SourceError.invalidResponse }
        let resources = json["resources"] as? [Any] ?? []
        let streamResource = resources.contains { resource in
            (resource as? String == "stream") || ((resource as? [String: Any])?["name"] as? String == "stream")
        }
        guard streamResource, types.contains(where: { ["movie", "series"].contains($0) }) else { throw SourceError.incompatibleAddon }
        return Addon(id: id, name: name, manifest: url, types: types,
                     prefixes: json["idPrefixes"] as? [String], supportsStreams: true)
    }
    func catalog(type: String, query: String) async throws -> [Media] {
        try await catalog(type: type, query: query, movieCategory: .all)
    }

    func catalog(type: String, query: String, movieCategory: MovieCategory) async throws -> [Media] {
        let base = HTTPClient.endpoint(metadata, ["catalog", type, "top"])
        let category = type == "movie" && query.isEmpty ? movieCategory : .all
        if category == .christmas { return try await christmasMovies() }

        let extra = query.isEmpty ? category.genre.map { ("genre", $0) } : ("search", query)
        guard let (name, value) = extra else {
            return try await loadCatalog(base.appendingPathExtension("json"))
        }
        // Encode the value separately from the add-on extra syntax.
        guard let encoded = value.addingPercentEncoding(withAllowedCharacters: .alphanumerics),
              let url = URL(string: base.absoluteString + "/\(name)=\(encoded).json") else { throw SourceError.invalidURL }
        return try await loadCatalog(url)
    }

    private func christmasMovies() async throws -> [Media] {
        let ids = MovieCategory.christmasMovieIDs
        let movies = await withTaskGroup(of: Media?.self, returning: [String: Media].self) { group in
            for id in ids {
                group.addTask {
                    let item = Media(id: id, provider: "addons", type: "movie", title: "")
                    return try? await details(item)
                }
            }
            var result: [String: Media] = [:]
            for await movie in group {
                if let movie { result[movie.id] = movie }
            }
            return result
        }
        try Task.checkCancellation()
        guard !movies.isEmpty else { throw SourceError.invalidResponse }
        return ids.compactMap { movies[$0] }
    }
    private func loadCatalog(_ url: URL) async throws -> [Media] {
        let json = try await http.json(url)
        guard let metas = json["metas"] as? [[String: Any]] else { throw SourceError.invalidResponse }
        return metas.compactMap(Self.media)
    }
    static func media(_ json: [String: Any]) -> Media? {
        guard let id = json["id"] as? String, let name = json["name"] as? String, let type = json["type"] as? String else { return nil }
        let videos = json["videos"] as? [[String: Any]] ?? []
        let episodes: [Episode] = videos.compactMap { v in
            guard let id = v["id"] as? String, let season = v["season"] as? Int, let episode = v["episode"] as? Int else { return nil }
            return Episode(id: id, title: v["title"] as? String ?? "Episode \(episode)", season: season, episode: episode)
        }.sorted { ($0.season, $0.episode) < ($1.season, $1.episode) }
        return Media(id: id, provider: "addons", type: type, title: name,
                     poster: (json["poster"] as? String).flatMap(URL.init(string:)),
                     summary: json["description"] as? String ?? "", year: json["releaseInfo"] as? String ?? (json["year"] as? Int).map(String.init) ?? "", episodes: episodes,
                     tmdbID: json["moviedb_id"] as? Int ?? (json["moviedb_id"] as? String).flatMap(Int.init) ?? json["tmdb_id"] as? Int,
                     imdbID: json["imdb_id"] as? String ?? id, backdrop: (json["background"] as? String).flatMap(URL.init(string:)),
                     originalTitle: json["originalTitle"] as? String ?? json["original_title"] as? String)
    }
    func details(_ media: Media) async throws -> Media {
        guard media.provider != "plex" else { throw SourceError.invalidResponse }
        let json = try await http.json(HTTPClient.endpoint(metadata, ["meta", media.type, media.id + ".json"]))
        guard let object = json["meta"] as? [String: Any], let result = Self.media(object) else { throw SourceError.invalidResponse }
        return result
    }
    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport {
        guard let selection = media.publicStreamSelection(episode: episode) else { return StreamReport() }
        let id = selection.episode?.id ?? selection.media.id
        let selected = addons.filter { $0.enabled && $0.supportsStreams && $0.types.contains(media.type) && ($0.prefixes == nil || $0.prefixes!.contains(where: id.hasPrefix)) }
        guard !selected.isEmpty else { return StreamReport(messages: ["Add a streaming add-on in Sources to watch this title."]) }
        return await withTaskGroup(of: StreamReport.self) { group in
            for addon in selected {
                group.addTask {
                    do {
                        let root = addon.manifest.deletingLastPathComponent()
                        let json = try await http.json(HTTPClient.endpoint(root, ["stream", media.type, id + ".json"]))
                        guard let raw = json["streams"] as? [[String: Any]] else { throw SourceError.invalidResponse }
                        var report = StreamReport()
                        var unsupported = 0
                        for (index, value) in raw.enumerated() {
                            let hints = value["behaviorHints"] as? [String: Any]
                            guard let string = value["url"] as? String, let url = URL(string: string),
                                  ["http", "https"].contains(url.scheme?.lowercased() ?? ""), url.host != nil,
                                  hints?["proxyHeaders"] == nil else { unsupported += 1; continue }
                            report.streams.append(IStreamSource(id: addon.id + ":\(index)", name: addon.name,
                                detail: value["description"] as? String ?? value["title"] as? String ?? value["name"] as? String ?? "Play stream", url: url,
                                audioLanguages: AudioLanguage.tags(value, labels: [value["name"] as? String ?? "", value["description"] as? String ?? value["title"] as? String ?? ""])))
                        }
                        if unsupported > 0 { report.messages.append("\(addon.name): \(unsupported) streams require a torrent engine, external player, or custom headers and are unavailable in this preview.") }
                        if raw.isEmpty { report.messages.append("\(addon.name): no streams found.") }
                        return report
                    } catch { return StreamReport(messages: ["\(addon.name): \(error.localizedDescription)"]) }
                }
            }
            var result = StreamReport()
            for await report in group { result.streams += report.streams; result.messages += report.messages }
            result.streams.sort { $0.name < $1.name }
            return result
        }
    }
}

// MARK: - MovieCategory

enum MovieCategory: String, CaseIterable, Identifiable {
    case all = "All Movies"
    case christmas = "Christmas Movies"
    case action = "Action"
    case adventure = "Adventure"
    case animation = "Animation"
    case biography = "Biography"
    case comedy = "Comedy"
    case crime = "Crime"
    case documentary = "Documentary"
    case drama = "Drama"
    case family = "Family"
    case fantasy = "Fantasy"
    case history = "History"
    case horror = "Horror"
    case mystery = "Mystery"
    case romance = "Romance"
    case scienceFiction = "Sci-Fi"
    case sport = "Sport"
    case thriller = "Thriller"
    case war = "War"
    case western = "Western"

    static let visibilityPreferenceKey = "iStreamShowMovieCategories"

    var id: Self { self }

    var label: String { self == .christmas ? "Holiday" : rawValue }

    var genre: String? {
        switch self {
        case .all, .christmas: nil
        default: rawValue
        }
    }

    // Keep this collection usable year-round, independent of seasonal catalog rankings.
    static let christmasMovieIDs = [
        "tt0099785", "tt0319343", "tt4729430", "tt2709692", "tt0097958", "tt0038650",
        "tt0338348", "tt0104940", "tt0111070", "tt0087056", "tt0116705", "tt0039628"
    ]
}

// MARK: - AudioLanguage

enum AudioLanguage: String, CaseIterable, Identifiable, Sendable {
    case all, en, es, fr, de, it, pt, hi, ta, te, ml, bn, ja, ko, zh, ar, ru, tr, nl, pl, th, id, sv
    var id: String { rawValue }
    var label: String {
        switch self {
        case .all: "All languages"
        case .en: "English"
        case .es: "Spanish"
        case .fr: "French"
        case .de: "German"
        case .it: "Italian"
        case .pt: "Portuguese"
        case .hi: "Hindi"
        case .ta: "Tamil"
        case .te: "Telugu"
        case .ml: "Malayalam"
        case .bn: "Bengali"
        case .ja: "Japanese"
        case .ko: "Korean"
        case .zh: "Chinese"
        case .ar: "Arabic"
        case .ru: "Russian"
        case .tr: "Turkish"
        case .nl: "Dutch"
        case .pl: "Polish"
        case .th: "Thai"
        case .id: "Indonesian"
        case .sv: "Swedish"
        }
    }
    var aliases: [String] {
        switch self {
        case .all: []
        case .en: ["en", "eng", "english"]
        case .es: ["es", "spa", "spanish", "espanol", "español", "castellano", "latino"]
        case .fr: ["fr", "fra", "fre", "french", "francais", "français"]
        case .de: ["de", "deu", "ger", "german", "deutsch"]
        case .it: ["it", "ita", "italian", "italiano"]
        case .pt: ["pt", "por", "portuguese", "português", "portugues", "brazilian"]
        case .hi: ["hi", "hin", "hindi"]
        case .ta: ["ta", "tam", "tamil"]
        case .te: ["te", "tel", "telugu"]
        case .ml: ["ml", "mal", "malayalam"]
        case .bn: ["bn", "ben", "bengali", "bangla"]
        case .ja: ["ja", "jpn", "japanese"]
        case .ko: ["ko", "kor", "korean"]
        case .zh: ["zh", "zho", "chi", "chinese", "mandarin", "cantonese"]
        case .ar: ["ar", "ara", "arabic"]
        case .ru: ["ru", "rus", "russian"]
        case .tr: ["tr", "tur", "turkish"]
        case .nl: ["nl", "nld", "dut", "dutch"]
        case .pl: ["pl", "pol", "polish"]
        case .th: ["th", "tha", "thai"]
        case .id: ["id", "ind", "indonesian"]
        case .sv: ["sv", "swe", "swedish"]
        }
    }
    static func codes(_ value: Any?) -> [String] {
        let values: [String]
        if let string = value as? String { values = [string] }
        else if let strings = value as? [String] { values = strings }
        else if let entries = value as? [[String: Any]] {
            values = entries.compactMap { ($0["language"] ?? $0["lang"] ?? $0["code"] ?? $0["name"]) as? String }
        } else { values = [] }
        let words = Set(values.flatMap { $0.lowercased().components(separatedBy: .letters.inverted) }.filter { !$0.isEmpty })
        return allCases.filter { $0 != .all && !$0.aliases.allSatisfy { !words.contains($0) } }.map(\.rawValue)
    }
    static func fromAudioLabels(_ labels: [String]) -> [String] {
        // Descriptive source labels can tag audio, but subtitle labels are never audio evidence.
        let audio = labels.map { $0.replacingOccurrences(of: #"(?i)\b(?:subs?|subtitles?|captions?|cc)\b.*$"#, with: "", options: .regularExpression) }
        // Two-letter words such as "it" or "Hi" are too ambiguous in free-form text.
        let words = Set(audio.flatMap { $0.lowercased().components(separatedBy: .letters.inverted) }.filter { !$0.isEmpty })
        return allCases.filter { language in
            language != .all && language.aliases.filter { $0.count > 3 }.contains(where: words.contains)
        }.map(\.rawValue)
    }
    static func tags(_ item: [String: Any], labels: [String] = []) -> [String] {
        let explicit = ["language", "languages", "audioLanguage", "audioLanguages", "audio_languages", "audio_tracks"]
            .flatMap { codes(item[$0]) }
        return Array(Set(explicit + fromAudioLabels(labels))).sorted()
    }
    func matchesAudioTrack(languageTag: String?, name: String) -> Bool {
        guard self != .all else { return false }
        if let taggedLanguage = Self.trackLanguage(for: languageTag) {
            return taggedLanguage == self
        }
        if let namedLanguage = Self.trackLanguage(for: name) {
            return namedLanguage == self
        }
        // VLC also exposes descriptive names such as "Track 2 - [Spanish]".
        // A short code buried in a name can be an unrelated word.
        let words = Set(name.lowercased().components(separatedBy: .letters.inverted))
        let languages = Self.allCases.filter { language in
            language.aliases.contains { $0.count >= 3 && words.contains($0) }
        }
        return languages == [self]
    }

    private static func trackLanguage(for value: String?) -> Self? {
        guard let value = value?.trimmingCharacters(in: .whitespacesAndNewlines).lowercased() else { return nil }
        let primary = value.split(whereSeparator: { $0 == "-" || $0 == "_" }).first.map(String.init)
        return allCases.first { language in
            language.aliases.contains(value) ||
                (primary.map { $0.count <= 3 && language.aliases.contains($0) } ?? false)
        }
    }

    func matches(_ stream: IStreamSource, includeUnknown: Bool = false) -> Bool {
        self == .all || stream.audioLanguages.contains(rawValue) || (includeUnknown && stream.audioLanguages.isEmpty)
    }
}

// MARK: - PlaybackQuality

enum PlaybackQuality {
    static let autoPlayPreferenceKey = "iStreamAutoPlayHighestQuality"

    // The resolver supplies these labels before playback. Adaptive and unlabeled streams
    // have no guaranteed resolution and rank below a known one.
    private static let tiers: [(Int, String)] = [
        (4320, #"\b(?:4320p?|8k)\b"#),
        (2160, #"\b(?:2160p?|4k|uhd|ultra[ -]?hd)\b"#),
        (1440, #"\b(?:1440p?|qhd|2k)\b"#),
        (1080, #"\b(?:1080[pi]?|fhd|full[ -]?hd)\b"#),
        (900, #"\b900p\b"#), (720, #"\b(?:720p?|hd)\b"#),
        (576, #"\b576[pi]?\b"#), (480, #"\b(?:480[pi]?|sd)\b"#),
        (360, #"\b360p?\b"#), (240, #"\b240p?\b"#)
    ]

    static func ordered(_ streams: [IStreamSource]) -> [IStreamSource] {
        let ranked = streams.enumerated().map { index, stream in
            let label = stream.detail.lowercased()
            let resolution = tiers.first { label.range(of: $0.1, options: .regularExpression) != nil }?.0 ?? 0
            return (stream: stream, resolution: resolution, index: index)
        }
        return ranked.sorted {
            if $0.resolution != $1.resolution { return $0.resolution > $1.resolution }
            if $0.stream.priority != $1.stream.priority { return $0.stream.priority < $1.stream.priority }
            return $0.index < $1.index
        }.map(\.stream)
    }
}

// MARK: - WebsiteTitlePath

struct WebsiteTitlePath {
    let id: String
    let kind: String
    let episode: Episode?

    init(tmdbID: Int, type: String, episode: Episode?) throws {
        guard tmdbID > 0 else { throw SourceError.invalidResponse }
        id = String(tmdbID)
        switch type {
        case "movie":
            kind = "movie"
            self.episode = nil
        case "series":
            guard let episode, episode.season >= 0, episode.episode > 0 else { throw SourceError.invalidResponse }
            kind = "tv"
            self.episode = episode
        default:
            throw SourceError.invalidResponse
        }
    }

    var components: [String] {
        [kind, id] + (episode.map { [String($0.season), String($0.episode)] } ?? [])
    }

    var query: [URLQueryItem] {
        [.init(name: "type", value: kind), .init(name: "id", value: id)] + episodeQuery
    }

    var episodeQuery: [URLQueryItem] {
        episode.map {
            [.init(name: "season", value: String($0.season)), .init(name: "episode", value: String($0.episode))]
        } ?? []
    }
}

// MARK: - WebsiteProviders

struct WebsiteSource: Codable, Identifiable, Hashable, Sendable {
    let id: String
    let name: String
    let homepage: URL
    var enabled = true
    static let defaults: [WebsiteSource] = [
        WebsiteSource(id: "7movies", name: "7Movies", homepage: URL(string: "https://7movies.ws")!),
        WebsiteSource(id: "rive", name: "Rive", homepage: URL(string: "https://www.rivestream.app")!),
        WebsiteSource(id: "nova", name: "NOVA", homepage: URL(string: "https://novahd.cc")!),
        WebsiteSource(id: "cineruv", name: "Cineruv", homepage: URL(string: "https://cineruv.website")!),
        WebsiteSource(id: "cinejoy", name: "Cinejoy via Cineruv", homepage: URL(string: "https://cinejoy.pk")!),
        WebsiteSource(id: "vumeto", name: "Vumeto", homepage: URL(string: "https://vumeto.live")!),
        WebsiteSource(id: "flicx", name: "Flicx", homepage: URL(string: "https://fli.cx")!),
        WebsiteSource(id: "q62", name: "Q62", homepage: URL(string: "https://q62flix.ws")!),
        WebsiteSource(id: "cno", name: "Cno Beta", homepage: URL(string: "https://beta.cno.to")!),
        WebsiteSource(id: "moonflix", name: "Moonflix", homepage: URL(string: "https://moonflix.website")!)
    ]
    static func restoring(_ saved: [WebsiteSource]) -> [WebsiteSource] {
        defaults.map { current in
            var value = current
            if let previous = saved.first(where: { $0.id == current.id }) { value.enabled = previous.enabled }
            else if current.id == "cinejoy", let cineruv = saved.first(where: { $0.id == "cineruv" }) { value.enabled = cineruv.enabled }
            return value
        }
    }
    var sharesCineruvLookup: Bool { id == "cineruv" || id == "cinejoy" }
    func matches(_ media: Media) -> Bool {
        id == "flicx" ? FlicxResolver.imdbID(for: media) != nil : media.tmdbID != nil
    }

    func resolver(http: HTTPClient = HTTPClient(), companion: WebsiteSource? = nil) -> (any WebsiteResolver)? {
        switch id {
        case "7movies": SevenMoviesResolver(http: http)
        case "rive": RiveResolver(http: http)
        case "nova": JSONWebsiteResolver(id: id, name: name, endpoint: URL(string: "https://novahd.cc/api/sources")!, http: http)
        case "cineruv", "cinejoy":
            JSONWebsiteResolver(id: id, name: name, endpoint: URL(string: "https://api.movenerds.space/api/stream")!,
                                http: http, companion: companion)
        case "vumeto": VumetoResolver(http: http)
        case "flicx": FlicxResolver(http: http)
        case "q62": Q62Resolver(http: http)
        case "cno": CnoResolver(http: http)
        case "moonflix": MoonflixResolver(http: http)
        default: nil
        }
    }
}

protocol WebsiteResolver: Sendable {
    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport
}

protocol TMDBWebsiteResolver: WebsiteResolver {
    func streams(tmdbID: Int, type: String, episode: Episode?) async throws -> StreamReport
}

extension TMDBWebsiteResolver {
    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport {
        guard let id = media.tmdbID else { throw SourceError.invalidResponse }
        return try await streams(tmdbID: id, type: media.type, episode: episode)
    }
}

struct SevenMoviesResolver: TMDBWebsiteResolver {
    var http = HTTPClient()
    let site = URL(string: "https://7movies.ws")!
    let embed = URL(string: "https://embed.vidrift.net")!
    func streams(tmdbID: Int, type: String, episode: Episode?) async throws -> StreamReport {
        let kind = type == "series" ? "tv" : "movie"
        var grant = URLRequest(url: site.appendingPathComponent("api/playback-token"))
        grant.httpMethod = "POST"
        grant.setValue("application/json", forHTTPHeaderField: "Content-Type")
        grant.setValue(site.absoluteString, forHTTPHeaderField: "Origin")
        grant.setValue(site.appendingPathComponent("\(kind)/\(tmdbID)/watch").absoluteString, forHTTPHeaderField: "Referer")
        grant.httpBody = try JSONSerialization.data(withJSONObject: ["tmdbId": tmdbID, "type": kind,
            "season": episode?.season ?? 0, "episode": episode?.episode ?? 0])
        let response = try await http.json(grant)
        guard let token = response["token"] as? String, !token.isEmpty else { throw SourceError.invalidResponse }
        var path = ["api", "source", kind, String(tmdbID)]
        if kind == "tv" {
            guard let episode else { throw SourceError.invalidResponse }
            path += [String(episode.season), String(episode.episode)]
        }
        // Follow the site's ordinary token flow. Tokens and signed links stay in memory.
        let sourcePath = path
        return await withTaskGroup(of: StreamReport.self) { group in
            for lane in ["titan", "atlas"] {
                group.addTask {
                    do {
                        var parts = URLComponents(url: HTTPClient.endpoint(embed, sourcePath), resolvingAgainstBaseURL: false)!
                        parts.queryItems = [URLQueryItem(name: "token", value: token), URLQueryItem(name: "provider", value: lane),
                                            URLQueryItem(name: "parent", value: site.host!), URLQueryItem(name: "nofallback", value: "1")]
                        var request = URLRequest(url: parts.url!)
                        request.setValue(site.absoluteString, forHTTPHeaderField: "Referer")
                        request.setValue(site.absoluteString, forHTTPHeaderField: "x-embed-parent")
                        let json = try await http.json(request)
                        var result = try Self.parse(json, lane: lane)
                        if result.streams.isEmpty { result.messages = ["7Movies · \(lane): no streams available."] }
                        return result
                    } catch { return StreamReport(messages: ["7Movies · \(lane): \(error.localizedDescription)"]) }
                }
            }
            var report = StreamReport()
            var seen = Set<URL>()
            for await result in group {
                report.streams += result.streams.filter { seen.insert($0.url).inserted }
                report.messages += result.messages
            }
            report.streams.sort { ($0.priority, $0.name, $0.id) < ($1.priority, $1.name, $1.id) }
            return report
        }
    }
    static func parse(_ json: [String: Any], lane: String = "primary") throws -> StreamReport {
        guard let raw = json["streams"] as? [[String: Any]] else { throw SourceError.invalidResponse }
        let streams: [IStreamSource] = raw.enumerated().compactMap { index, item in
            // Some sources intentionally leave url empty and supply a ready-to-play proxyUrl.
            let proxy = item["proxyUrl"] as? String
            let direct = item["url"] as? String
            let candidate = (proxy?.isEmpty == false ? proxy : direct) ?? ""
            guard !candidate.isEmpty, let url = URL(string: candidate, relativeTo: URL(string: "https://embed.vidrift.net")!)?.absoluteURL,
                  ["https", "http"].contains(url.scheme), url.host != nil else { return nil }
            let provider = item["provider"] as? String ?? json["provider"] as? String ?? "Primary"
            let quality = item["quality"] as? String ?? json["quality"] as? String ?? "HLS"
            let label = item["name"] as? String ?? "Stream \(index + 1)"
            return IStreamSource(id: "7movies:\(lane):\(index)", name: "7Movies · \(provider)",
                          detail: quality + " · " + label, url: url, priority: item["direct"] as? Bool == true ? 0 : 1, audioLanguages: AudioLanguage.tags(item, labels: [label, quality]))
        }
        return StreamReport(streams: streams, messages: streams.isEmpty ? ["7Movies: no playable streams found."] : [])
    }
}

struct RiveResolver: TMDBWebsiteResolver {
    var http = HTTPClient()
    let root = URL(string: "https://scrapper.rivestream.app/api/provider")!
    func streams(tmdbID: Int, type: String, episode: Episode?) async throws -> StreamReport {
        await withTaskGroup(of: StreamReport.self) { group in
            // The public provider list includes inactive lanes. These two were verified for this preview.
            for provider in ["citadel", "primevids", "riven", "rift"] {
                group.addTask {
                    do {
                        var parts = URLComponents(url: root, resolvingAgainstBaseURL: false)!
                        parts.queryItems = [URLQueryItem(name: "provider", value: provider), URLQueryItem(name: "id", value: String(tmdbID))]
                        if type == "series", let episode {
                            parts.queryItems! += [URLQueryItem(name: "season", value: String(episode.season)), URLQueryItem(name: "episode", value: String(episode.episode))]
                        }
                        var request = URLRequest(url: parts.url!)
                        request.setValue("https://www.rivestream.app/", forHTTPHeaderField: "Referer")
                        let json = try await http.json(request)
                        return Self.parse(json, provider: provider)
                    } catch { return StreamReport(messages: ["Rive · \(provider): \(error.localizedDescription)"]) }
                }
            }
            var report = StreamReport()
            for await result in group { report.streams += result.streams; report.messages += result.messages }
            return report
        }
    }
    static func nativeURL(_ value: URL) -> URL? {
        var url = value
        // This public web client adds a CORS-only relay. Native playback can use the supplied media URL directly.
        if url.host == "cors.corsflix.net", ["/m3u8", "/proxy"].contains(url.path),
           let raw = URLComponents(url: url, resolvingAgainstBaseURL: false)?.queryItems?.first(where: { $0.name == "url" })?.value,
           let direct = URL(string: raw) { url = direct }
        guard ["http", "https"].contains(url.scheme), url.host != nil, url.user == nil, url.password == nil else { return nil }
        return url
    }
    static func parse(_ json: [String: Any], provider: String) -> StreamReport {
        let data = json["data"] as? [String: Any]
        let raw = data?["sources"] as? [[String: Any]] ?? []
        let streams: [IStreamSource] = raw.enumerated().compactMap { index, item in
            guard let string = item["url"] as? String, let rawURL = URL(string: string),
                  let url = Self.nativeURL(rawURL) else { return nil }
            return IStreamSource(id: "rive:\(provider):\(index)", name: "Rive · \(item["source"] as? String ?? provider)",
                          detail: item["quality"] as? String ?? "HLS", url: url, audioLanguages: AudioLanguage.tags(item, labels: [item["quality"] as? String ?? ""]))
        }
        return StreamReport(streams: streams, messages: streams.isEmpty ? ["Rive · \(provider): no streams found."] : [])
    }
}

struct StreamingProvider: MediaProvider {
    var http = HTTPClient()
    let addons: AddonProvider
    var websites: [WebsiteSource]
    func catalog(type: String, query: String) async throws -> [Media] { try await addons.catalog(type: type, query: query) }
    func details(_ media: Media) async throws -> Media { try await addons.details(media) }
    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport {
        var report = StreamReport()
        for await partial in reports(media, episode: episode) { report.merge(partial) }
        return report
    }
    func reports(_ input: Media, episode selection: Episode?) -> AsyncStream<StreamReport> {
        guard let (media, episode) = input.publicStreamSelection(episode: selection) else {
            return AsyncStream { $0.finish() }
        }
        return AsyncStream { continuation in
            let task = Task {
                var operations: [@Sendable () async -> StreamReport] = []
                if addons.addons.contains(where: \.enabled) {
                    operations.append {
                        (try? await addons.streams(media, episode: episode)) ?? StreamReport(messages: ["Streaming add-ons could not be reached."])
                    }
                }
                let enabled = websites.filter(\.enabled)
                let matches = enabled.filter { $0.matches(media) }
                let cineruvSources = matches.filter(\.sharesCineruvLookup)
                for website in matches {
                    if website.sharesCineruvLookup && website.id != cineruvSources.first?.id { continue }
                    let companion = website.sharesCineruvLookup ? cineruvSources.dropFirst().first : nil
                    operations.append {
                        guard let resolver = website.resolver(http: http, companion: companion) else { return StreamReport(messages: ["\(website.name): adapter unavailable."]) }
                        do { return try await resolver.streams(media, episode: episode) }
                        catch {
                            let names = [website.name, companion?.name].compactMap { $0 }.joined(separator: " / ")
                            return StreamReport(messages: ["\(names): \(error.localizedDescription)"])
                        }
                    }
                }
                if matches.isEmpty && !enabled.isEmpty {
                    continuation.yield(StreamReport(messages: ["The enabled website sources could not match this title’s identifiers."]))
                } else if operations.isEmpty {
                    continuation.yield(StreamReport(messages: ["Enable a website source or add-on in Sources."]))
                }
                await withTaskGroup(of: StreamReport.self) { group in
                    var iterator = operations.makeIterator()
                    for _ in 0..<min(3, operations.count) {
                        if let operation = iterator.next() { group.addTask { await operation() } }
                    }
                    while let result = await group.next() {
                        guard !Task.isCancelled else { group.cancelAll(); break }
                        continuation.yield(result)
                        if let operation = iterator.next() { group.addTask { await operation() } }
                    }
                }
                continuation.finish()
            }
            continuation.onTermination = { _ in task.cancel() }
        }
    }
}

extension StreamReport {
    mutating func merge(_ other: StreamReport) {
        for stream in other.streams {
            if let index = streams.firstIndex(where: { $0.url == stream.url }) {
                streams[index].audioLanguages = Array(Set(streams[index].audioLanguages + stream.audioLanguages)).sorted()
                streams[index].priority = min(streams[index].priority, stream.priority)
                if streams[index].referer == nil { streams[index].referer = stream.referer }
                if streams[index].fileExtension == nil { streams[index].fileExtension = stream.fileExtension }
            } else { streams.append(stream) }
        }
        messages += other.messages.filter { !messages.contains($0) }
        streams.sort { ($0.priority, $0.name, $0.detail, $0.id) < ($1.priority, $1.name, $1.detail, $1.id) }
    }
}

// MARK: - JSONWebsiteResolver

struct JSONWebsiteResolver: TMDBWebsiteResolver {
    let id: String
    let name: String
    let endpoint: URL
    var http = HTTPClient()
    var companion: WebsiteSource? = nil
    func streams(tmdbID: Int, type: String, episode: Episode?) async throws -> StreamReport {
        var parts = URLComponents(url: endpoint, resolvingAgainstBaseURL: false)!
        let kind = type == "series" ? (id == "nova" ? "show" : "tv") : "movie"
        parts.queryItems = [URLQueryItem(name: "tmdbId", value: String(tmdbID)), URLQueryItem(name: "type", value: kind)]
        if type == "series" {
            guard let episode else { throw SourceError.invalidResponse }
            parts.queryItems! += [URLQueryItem(name: "season", value: String(episode.season)), URLQueryItem(name: "episode", value: String(episode.episode))]
        }
        let json = try await http.json(parts.url!)
        guard let companion else { return try Self.parse(json, id: id, name: name, origin: endpoint) }
        var report = StreamReport()
        for (feedID, feedName) in [(id, name), (companion.id, companion.name)] {
            do { report.merge(try Self.parse(json, id: feedID, name: feedName, origin: endpoint)) }
            catch { report.merge(StreamReport(messages: ["\(feedName): \(error.localizedDescription)"])) }
        }
        return report
    }
    private static func headersSupported(_ item: [String: Any], url: URL, origin: URL, id: String) -> Bool {
        let headers = item["headers"] as? [String: String] ?? [:]
        if headers.isEmpty { return true }
        // Cineruv returns the upstream request headers beside an already-rewritten media proxy URL.
        // Its server applies these headers; the native client should not forward them to the proxy.
        return ["cineruv", "cinejoy"].contains(id) && item["requiresProxy"] as? Bool == true &&
            url.scheme == "https" && url.host == origin.host && url.port == origin.port &&
            url.path.hasPrefix("/api/proxy/") && headers.keys.allSatisfy { ["referer", "origin", "user-agent"].contains($0.lowercased()) }
    }
    static func parse(_ json: [String: Any], id: String, name: String, origin: URL) throws -> StreamReport {
        var raw: [[String: Any]]
        let providers = json["allProviders"] as? [String: Any] ?? [:]
        let cinejoy = providers["cinejoy"] as? [[String: Any]] ?? []
        if id == "cinejoy" {
            raw = cinejoy
        } else if id == "cineruv" {
            guard let primary = json["primarySources"] as? [[String: Any]] else { throw SourceError.invalidResponse }
            let cinejoyURLs = Set(cinejoy.compactMap { ($0["url"] as? String).flatMap { URL(string: $0, relativeTo: origin)?.absoluteURL } })
            raw = primary
            for key in providers.keys.sorted() where key != "cinejoy" { raw += providers[key] as? [[String: Any]] ?? [] }
            raw.removeAll { item in
                guard let value = item["url"] as? String, let url = URL(string: value, relativeTo: origin)?.absoluteURL else { return false }
                return cinejoyURLs.contains(url)
            }
        } else {
            guard let sources = json["sources"] as? [[String: Any]] else { throw SourceError.invalidResponse }
            raw = sources
        }
        var seen = Set<URL>()
        let streams: [IStreamSource] = raw.enumerated().compactMap { index, item in
            guard let string = item["url"] as? String, !string.isEmpty,
                  let url = URL(string: string, relativeTo: origin)?.absoluteURL,
                  ["https", "http"].contains(url.scheme), url.host != nil, url.user == nil, url.password == nil,
                  id != "cinejoy" || (url.scheme == "https" && (item["type"] as? String)?.lowercased() == "hls"),
                  !["iframe", "embed", "torrent"].contains(item["type"] as? String ?? ""),
                  headersSupported(item, url: url, origin: origin, id: id),
                  seen.insert(url).inserted else { return nil }
            let label = item["name"] as? String ?? item["providerName"] as? String ?? item["provider"] as? String ?? "Stream \(index + 1)"
            let quality = item["quality"] as? String ?? item["type"] as? String ?? "Stream"
            return IStreamSource(id: "\(id):\(index)", name: name + " · " + label,
                          detail: quality, url: url, priority: item["requiresProxy"] as? Bool == true ? 1 : 0,
                          audioLanguages: AudioLanguage.tags(item, labels: [label, quality]))
        }
        return StreamReport(streams: streams, messages: streams.isEmpty ? ["\(name): no compatible streams found."] : [])
    }
}

// MARK: - FlicxResolver

struct FlicxResolver: WebsiteResolver {
    var http = HTTPClient()
    private static let site = URL(string: "https://fli.cx")!

    static func imdbID(for media: Media) -> String? {
        [media.imdbID, media.id].compactMap { $0 }.first { id in
            id.range(of: #"^tt[0-9]{7,12}$"#, options: .regularExpression) != nil
        }
    }

    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport {
        guard let imdbID = Self.imdbID(for: media),
              media.type == "movie" || (media.type == "series" && episode != nil) else {
            throw SourceError.invalidResponse
        }
        let episode = media.type == "series" ? episode : nil
        let endpoint = HTTPClient.endpoint(Self.site, ["api", "sources", imdbID])
        var url = URLComponents(url: endpoint, resolvingAgainstBaseURL: false)!
        if let episode {
            url.queryItems = [.init(name: "s", value: String(episode.season)),
                              .init(name: "e", value: String(episode.episode))]
        }
        let response = try await http.json(url.url!)
        return try Self.parse(response, imdbID: imdbID, episode: episode)
    }

    static func parse(_ response: [String: Any], imdbID: String, episode: Episode?) throws -> StreamReport {
        guard response["imdb"] as? String == imdbID,
              response["season"] as? Int == episode?.season,
              response["episode"] as? Int == episode?.episode,
              let sources = response["sources"] as? [[String: Any]] else {
            throw SourceError.invalidResponse
        }
        for source in sources {
            guard source["group"] as? String == "dedicated", source["kind"] as? String == "hls",
                  source["has"] as? Bool == true, let path = source["src"] as? String,
                  let url = URL(string: path, relativeTo: site)?.absoluteURL, url.scheme == "https",
                  url.port == nil, url.user == nil, url.password == nil, url.pathExtension == "m3u8",
                  (url.host == site.host && url.path.hasPrefix("/api/s/")) ||
                    (url.host == "s.fli.cx" && url.path.hasPrefix("/s/")) else { continue }
            let quality = source["quality"] as? String ?? "HLS"
            return StreamReport(streams: [IStreamSource(id: "flicx:dedicated", name: "Flicx", detail: quality, url: url,
                                                  audioLanguages: AudioLanguage.tags(source))])
        }
        return StreamReport(messages: ["Flicx: no dedicated stream found."])
    }
}

// MARK: - MoonflixResolver

struct MoonflixResolver: TMDBWebsiteResolver {
    var http = HTTPClient()
    func streams(tmdbID: Int, type: String, episode: Episode?) async throws -> StreamReport {
        await withTaskGroup(of: StreamReport.self) { group in
            for backup in [false, true] {
                group.addTask {
                    do {
                        let root = URL(string: backup ? "https://vidzy-0aej.onrender.com/api/stream" : "https://vidbolt.onrender.com/api/stream")!
                        var parts = URLComponents(url: root, resolvingAgainstBaseURL: false)!
                        parts.queryItems = [URLQueryItem(name: "tmdb", value: String(tmdbID))]
                        if type == "series", let episode {
                            parts.queryItems! += [URLQueryItem(name: "s", value: String(episode.season)), URLQueryItem(name: "e", value: String(episode.episode))]
                            if backup { parts.queryItems!.append(URLQueryItem(name: "type", value: "tv")) }
                        } else { parts.queryItems!.append(URLQueryItem(name: "type", value: "movie")) }
                        let json = try await http.json(parts.url!)
                        return Self.parse(json, backup: backup)
                    } catch { return StreamReport(messages: ["Moonflix\(backup ? " backup" : ""): \(error.localizedDescription)"]) }
                }
            }
            var report = StreamReport()
            for await result in group { report.merge(result) }
            return report
        }
    }
    static func parse(_ json: [String: Any], backup: Bool) -> StreamReport {
        guard json["available"] as? Bool != false else { return StreamReport(messages: ["Moonflix: title unavailable."]) }
        var sources = json["sources"] as? [[String: Any]] ?? []
        if let url = json["m3u8"] as? String { sources.append(["url": url]) }
        if sources.isEmpty, let path = json["m3u8_path"] as? String, let base = json["_base"] as? String,
           let url = URL(string: path, relativeTo: URL(string: base))?.absoluteURL { sources.append(["url": url.absoluteString]) }
        let streams: [IStreamSource] = sources.enumerated().compactMap { index, source in
            guard let value = source["url"] as? String, let url = URL(string: value), ["https", "http"].contains(url.scheme), url.host != nil else { return nil }
            return IStreamSource(id: "moonflix:\(backup):\(index)", name: backup ? "Moonflix · Backup" : "Moonflix",
                          detail: source["quality"] as? String ?? "HLS", url: url, priority: backup ? 2 : 0,
                          audioLanguages: AudioLanguage.tags(source),
                          referer: URL(string: backup ? "https://player.vidzee.wtf/" : "https://embed.filmu.in/"))
        }
        return StreamReport(streams: streams, messages: streams.isEmpty ? ["Moonflix: no streams found."] : [])
    }
}

// MARK: - Q62Resolver

struct Q62Resolver: WebsiteResolver {
    var http = HTTPClient()
    private let api = URL(string: "https://api.q62flix.ws")!
    private static let mediaOrigin = URL(string: "https://proxy.7movie.ws")!

    private struct SearchResult: Decodable {
        struct Title: Decodable {
            let id: String
            let tmdbId: Int?
        }
        let content: [Title]
    }

    private struct Season: Decodable {
        let id: String
        let seasonNumber: Int
    }

    private struct Chapter: Decodable {
        let id: String
        let episodeNumber: Int
    }

    private struct Release: Decodable {
        struct Video: Decodable { let resolution: Int? }
        struct Audio: Decodable { let language: String? }
        let m3u8Url: String?
        let video: [Video]?
        let audios: [Audio]?
    }

    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport {
        let series = media.type == "series"
        guard let tmdbID = media.tmdbID, series || media.type == "movie", !series || episode != nil else {
            throw SourceError.invalidResponse
        }
        let kind = series ? "tvshow" : "movie"
        let query = [URLQueryItem(name: "q", value: media.title), .init(name: "size", value: "20")]
        let search: SearchResult = try await load([kind], query: query)
        guard let title = search.content.first(where: { $0.tmdbId == tmdbID }) else {
            return StreamReport(messages: ["Q62: title unavailable."])
        }

        let release: Release
        if let episode, series {
            let seasons: [Season] = try await load([kind, title.id, "season"])
            guard let season = seasons.first(where: { $0.seasonNumber == episode.season }) else {
                return StreamReport(messages: ["Q62: season unavailable."])
            }
            let chapters: [Chapter] = try await load(["season", season.id, "episode"])
            guard let chapter = chapters.first(where: { $0.episodeNumber == episode.episode }) else {
                return StreamReport(messages: ["Q62: episode unavailable."])
            }
            release = try await load(["season", season.id, "episode", chapter.id, "release"])
        } else {
            release = try await load([kind, title.id, "release"])
        }

        guard let path = release.m3u8Url, let url = Self.playlistURL(path) else {
            return StreamReport(messages: ["Q62: no native stream found."])
        }
        let resolution = release.video?.compactMap(\.resolution).max()
        let languages = AudioLanguage.codes(release.audios?.compactMap(\.language) ?? [])
        return StreamReport(streams: [
            IStreamSource(id: "q62:release", name: "Q62", detail: resolution.map { "\($0)p" } ?? "HLS",
                   url: url, audioLanguages: languages)
        ])
    }

    static func playlistURL(_ path: String) -> URL? {
        guard path.hasPrefix("/stream/"), let url = URL(string: path, relativeTo: mediaOrigin)?.absoluteURL,
              url.host == mediaOrigin.host, url.path.hasPrefix("/stream/"), url.pathExtension == "m3u8" else { return nil }
        return url
    }

    private func load<T: Decodable>(_ path: [String], query: [URLQueryItem] = []) async throws -> T {
        let endpoint = HTTPClient.endpoint(api, path)
        var url = URLComponents(url: endpoint, resolvingAgainstBaseURL: false)!
        if !query.isEmpty { url.queryItems = query }
        let data = try await http.data(URLRequest(url: url.url!), timeout: 12)
        return try JSONDecoder().decode(T.self, from: data)
    }
}

// MARK: - CnoResolver

struct CnoResolver: TMDBWebsiteResolver {
    var http = HTTPClient()
    private let beta = URL(string: "https://beta.cno.to")!

    func streams(tmdbID: Int, type: String, episode: Episode?) async throws -> StreamReport {
        let title = try WebsiteTitlePath(tmdbID: tmdbID, type: type, episode: episode)
        let master = HTTPClient.endpoint(beta, ["screen", "master"] + title.components)
        let data = try await http.data(URLRequest(url: master), timeout: 12)
        guard let playlist = String(data: data, encoding: .utf8), playlist.hasPrefix("#EXTM3U"),
              playlist.contains("#EXT-X-STREAM-INF:") else {
            return StreamReport(messages: ["Cno Beta: no native stream found."])
        }
        return StreamReport(streams: [IStreamSource(id: "cno:dedicated", name: "Cno Beta", detail: "HLS", url: master)])
    }
}

// MARK: - VumetoResolver

struct VumetoResolver: TMDBWebsiteResolver {
    var http = HTTPClient()
    private let player = URL(string: "https://vumeto.xyz")!

    func streams(tmdbID: Int, type: String, episode: Episode?) async throws -> StreamReport {
        let titlePath = try WebsiteTitlePath(tmdbID: tmdbID, type: type, episode: episode)
        let playerURL = HTTPClient.endpoint(player, ["embed"] + titlePath.components)
        let html = try await http.data(URLRequest(url: playerURL), timeout: 12)
        guard let page = String(data: html, encoding: .utf8),
              let match = try? NSRegularExpression(pattern: #"<meta\s+name="vumeto-session"\s+content="([A-Za-z0-9_-]{1,256})""#)
                  .firstMatch(in: page, range: NSRange(page.startIndex..., in: page)),
              let range = Range(match.range(at: 1), in: page) else {
            throw SourceError.invalidResponse
        }
        let session = String(page[range])
        return await withTaskGroup(of: StreamReport.self) { group in
            for (id, name) in [("stream-library", "Astra"), ("moviebox-0930", "Orion"), ("uwu", "Kumo")] {
                group.addTask {
                    do {
                        var components = URLComponents(url: player.appendingPathComponent("_player/resolve"), resolvingAgainstBaseURL: false)!
                        components.queryItems = titlePath.query + [URLQueryItem(name: "provider", value: id)]
                        var request = URLRequest(url: components.url!)
                        request.setValue(session, forHTTPHeaderField: "X-Vumeto-Session")
                        let response = try await http.json(request, timeout: 18)
                        return Self.parse(response, id: id, name: name)
                    } catch {
                        return StreamReport(messages: ["Vumeto · \(name): \(error.localizedDescription)"])
                    }
                }
            }
            var report = StreamReport()
            for await result in group { report.merge(result) }
            if report.streams.isEmpty && report.messages.isEmpty {
                report.messages = ["Vumeto: no direct streams found."]
            }
            return report
        }
    }

    static func parse(_ response: [String: Any], id: String, name: String) -> StreamReport {
        let sources = response["sources"] as? [[String: Any]] ?? []
        let streams: [IStreamSource] = sources.enumerated().compactMap { index, source in
            guard let url = [source["directUrl"], source["url"]].compactMap({ candidate -> URL? in
                guard let value = candidate as? String, let url = URL(string: value),
                      url.scheme == "https", url.host != nil, url.user == nil, url.password == nil else { return nil }
                return url
            }).first else { return nil }
            let label = source["label"] as? String ?? ""
            return IStreamSource(id: "vumeto:\(id):\(index)", name: "Vumeto · \(name)",
                          detail: source["quality"] as? String ?? "Auto", url: url,
                          audioLanguages: AudioLanguage.tags(source, labels: [label]))
        }
        return StreamReport(streams: streams)
    }
}

// MARK: - AnimeProvider

struct AnimeSite: Decodable, Identifiable, Sendable {
    let id: String
    let name: String
    let homepage: URL
    var path: String?
    var query: String?
    var adapter: String?

    static func load() -> [Self] {
        guard let url = Bundle.main.url(forResource: "AnimeSources", withExtension: "json"),
              let data = try? Data(contentsOf: url) else { return [] }
        return (try? JSONDecoder().decode([Self].self, from: data)) ?? []
    }

    func link(title: String) -> URL {
        guard let path, let query, var parts = URLComponents(url: homepage, resolvingAgainstBaseURL: false) else { return homepage }
        parts.path = path
        parts.queryItems = [URLQueryItem(name: query, value: title)]
        return parts.url ?? homepage
    }
}

struct AnimeProvider: MediaProvider {
    var http = HTTPClient()
    let sites: [AnimeSite]
    private static let fields = """
        id title { english romaji } countryOfOrigin format status episodes nextAiringEpisode { episode }
        description(asHtml: false) startDate { year } coverImage { large } bannerImage
        """
    static let pageSize = 24

    func catalog(type: String, query: String) async throws -> [Media] {
        try await page(query: query, number: 1).items
    }

    func page(query: String, number: Int) async throws -> (items: [Media], hasMore: Bool) {
        let search = query.trimmingCharacters(in: .whitespacesAndNewlines)
        let argument = search.isEmpty ? "sort: TRENDING_DESC" : "search: $search, sort: SEARCH_MATCH"
        let definition = search.isEmpty ? "" : ", $search: String!"
        var variables: [String: Any] = ["page": number]
        if !search.isEmpty { variables["search"] = search }
        let data = try await catalogRequest("""
            query ($page: Int!\(definition)) {
                Page(page: $page, perPage: \(Self.pageSize)) {
                    pageInfo { hasNextPage }
                    media(type: ANIME, isAdult: false, \(argument)) { \(Self.fields) }
                }
            }
            """, variables: variables)
        guard let page = data["Page"] as? [String: Any],
              let entries = page["media"] as? [[String: Any]] else { throw SourceError.invalidResponse }
        return (entries.compactMap { Self.media($0, includeEpisodes: false) },
                (page["pageInfo"] as? [String: Any])?["hasNextPage"] as? Bool ?? false)
    }

    func details(_ media: Media) async throws -> Media {
        guard let id = Int(media.id), id > 0 else { throw SourceError.invalidResponse }
        let result = try await catalogRequest("""
            query ($id: Int!) { Media(id: $id, type: ANIME, isAdult: false) { \(Self.fields) } }
            """, variables: ["id": id])
        guard let row = result["Media"] as? [String: Any], let title = Self.media(row, includeEpisodes: true) else {
            throw SourceError.invalidResponse
        }
        return title
    }

    private func catalogRequest(_ query: String, variables: [String: Any]) async throws -> [String: Any] {
        var request = URLRequest(url: URL(string: "https://graphql.anilist.co")!)
        request.httpMethod = "POST"
        request.setValue("application/json", forHTTPHeaderField: "Content-Type")
        request.httpBody = try JSONSerialization.data(withJSONObject: ["query": query, "variables": variables])
        let result = try await http.json(request)
        guard let data = result["data"] as? [String: Any] else { throw SourceError.invalidResponse }
        return data
    }

    private static func media(_ row: [String: Any], includeEpisodes: Bool) -> Media? {
        guard let id = row["id"] as? Int, let names = row["title"] as? [String: Any],
              let name = names["english"] as? String ?? names["romaji"] as? String else { return nil }
        let originalLanguage = ["JP": "ja", "CN": "zh", "TW": "zh", "KR": "ko"][row["countryOfOrigin"] as? String ?? ""]
        let isMovie = row["format"] as? String == "MOVIE"
        let episodeCount = row["episodes"] as? Int ?? 0
        let nextEpisode = (row["nextAiringEpisode"] as? [String: Any])?["episode"] as? Int
        let available = row["status"] as? String == "NOT_YET_RELEASED" ? 0 : (nextEpisode.map { $0 - 1 } ?? episodeCount)
        let count = includeEpisodes && !isMovie ? min(5000, max(0, available)) : 0
        let episodes = (0..<count).map { index in
            Episode(id: "anime:\(id):\(index + 1)", title: "Episode \(index + 1)", season: 1, episode: index + 1)
        }
        let description = (row["description"] as? String ?? "")
            .replacingOccurrences(of: "<br\\s*/?>", with: "\n", options: [.regularExpression, .caseInsensitive])
            .replacingOccurrences(of: "<[^>]+>", with: "", options: .regularExpression)
        return Media(id: String(id), provider: "anime", type: isMovie ? "movie" : "series", title: name,
                     poster: ((row["coverImage"] as? [String: Any])?["large"] as? String).flatMap(URL.init(string:)),
                     summary: description, year: ((row["startDate"] as? [String: Any])?["year"] as? Int).map(String.init) ?? "",
                     episodes: episodes, backdrop: (row["bannerImage"] as? String).flatMap(URL.init(string:)),
                     animeSearchTitle: names["romaji"] as? String, animeOriginalLanguage: originalLanguage)
    }

    func streams(_ media: Media, episode: Episode?) async throws -> StreamReport {
        var combined = StreamReport()
        for await report in reports(media, episode: episode) {
            combined.streams += report.streams
            combined.messages += report.messages
        }
        return combined
    }

    func reports(_ media: Media, episode: Episode?) -> AsyncStream<StreamReport> {
        AsyncStream { continuation in
            let task = Task {
                let native = sites.filter { $0.adapter != nil }
                await withTaskGroup(of: StreamReport.self) { group in
                    for site in native {
                        group.addTask {
                            let streams = await self.resolve(site, media: media, episode: episode?.episode ?? 1)
                            return StreamReport(streams: streams, messages: streams.isEmpty ? ["\(site.name): no in-app streams found."] : [])
                        }
                    }
                    for await report in group where !Task.isCancelled { continuation.yield(report) }
                }
                if native.isEmpty && !Task.isCancelled {
                    continuation.yield(StreamReport(messages: ["No in-app Anime sources are enabled."]))
                }
                continuation.finish()
            }
            continuation.onTermination = { _ in task.cancel() }
        }
    }

    private func resolve(_ site: AnimeSite, media: Media, episode: Int) async -> [IStreamSource] {
        switch site.adapter {
        case "animex": return await AnimeXResolver(http: http).streams(site: site, media: media, episode: episode)
        case "anilight": return await AniLightResolver(http: http).streams(site: site, media: media, episode: episode)
        case "animo": return await AnimoResolver(http: http).streams(site: site, media: media, episode: episode)
        default: return []
        }
    }
}

// MARK: - AniLightResolver

struct AniLightResolver: Sendable {
    let http: HTTPClient
    private static let api = URL(string: "https://api.anilight.live/api")!

    func streams(site: AnimeSite, media: Media, episode: Int) async -> [IStreamSource] {
        guard let id = Int(media.id), id > 0, episode > 0 else { return [] }
        var session = URLRequest(url: Self.api.appendingPathComponent("sources/session"))
        session.httpMethod = "POST"
        session.setValue("application/json", forHTTPHeaderField: "Content-Type")
        session.httpBody = Data("{}".utf8)
        guard let credentials = try? await http.json(session, timeout: 8),
              let token = credentials["sessionToken"] as? String, !token.isEmpty else { return [] }

        async let sub = sources(site: site, id: id, episode: episode, mode: "sub", language: media.animeOriginalLanguage, token: token)
        async let dub = sources(site: site, id: id, episode: episode, mode: "dub", language: "en", token: token)
        return await sub + dub
    }

    private func sources(site: AnimeSite, id: Int, episode: Int, mode: String, language: String?, token: String) async -> [IStreamSource] {
        var endpoint = URLComponents(url: Self.api.appendingPathComponent("sources"), resolvingAgainstBaseURL: false)!
        endpoint.queryItems = [.init(name: "id", value: String(id)), .init(name: "episode", value: String(episode)),
                               .init(name: "language", value: mode)]
        guard let url = endpoint.url else { return [] }
        var request = URLRequest(url: url)
        request.setValue(token, forHTTPHeaderField: "x-source-session")
        guard let payload = try? await http.json(request, timeout: 8) else { return [] }
        return Self.parse(payload, site: site, id: id, language: language, mode: mode)
    }

    static func parse(_ payload: [String: Any], site: AnimeSite, id: Int, language: String?, mode: String = "sub") -> [IStreamSource] {
        guard payload["animeId"] as? Int == id, let rows = payload["sources"] as? [[String: Any]] else { return [] }
        var seen = Set<URL>()
        return rows.enumerated().flatMap { index, row -> [IStreamSource] in
            guard let kind = (row["type"] as? String)?.lowercased(), ["mp4", "hls", "m3u8"].contains(kind) else { return [] }
            let values = (row["url"] as? [String]) ?? (row["url"] as? String).map { [$0] } ?? []
            let quality = row["quality"] as? String ?? ""
            let format = kind == "mp4" ? "MP4" : "HLS"
            let detail = quality.range(of: #"^(?:[0-9]{3,4}p|[248]K)$"#, options: [.regularExpression, .caseInsensitive]) != nil
                ? "\(quality) · \(format)" : format
            guard let url = values.lazy.compactMap({ playbackURL($0, allowOpaque: kind == "mp4") }).first, seen.insert(url).inserted else { return [] }
            return [IStreamSource(id: "\(site.id)|\(mode)|\(kind)|\(quality)|\(index)", name: site.name,
                           detail: detail, url: url,
                           audioLanguages: language.map { [$0] } ?? [], fileExtension: kind == "mp4" ? "mp4" : nil)]
        }
    }

    private static func playbackURL(_ value: String, allowOpaque: Bool) -> URL? {
        if let url = URL(string: value), url.scheme != nil {
            guard url.scheme == "https", url.host != nil, url.user == nil, url.password == nil else { return nil }
            return url
        }
        // The API returns opaque media references as well as complete URLs.
        guard allowOpaque, value.count <= 4096,
              value.range(of: #"^[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+$"#, options: .regularExpression) != nil else { return nil }
        return Self.api.appendingPathComponent("lb/e").appendingPathComponent(value)
    }
}

// MARK: - AnimeXResolver

struct AnimeXResolver: Sendable {
    let http: HTTPClient
    private static let player = URL(string: "https://plyr.animex.one/e")!
    private static let sources = URL(string: "https://pp.animex.one/rest/api/sources")!

    func streams(site: AnimeSite, media: Media, episode: Int) async -> [IStreamSource] {
        guard let id = Int(media.id), id > 0, episode > 0 else { return [] }
        let page = HTTPClient.endpoint(Self.player, [String(id), String(episode)])
        guard let html = try? await http.data(URLRequest(url: page), timeout: 8),
              let reference = Self.reference(in: String(decoding: html, as: UTF8.self), id: id, episode: episode) else { return [] }

        return await withTaskGroup(of: [IStreamSource].self) { group in
            for (mode, language) in [("sub", media.animeOriginalLanguage), ("dub", "en")] {
                for provider in ["nero", "zuna"] {
                    group.addTask {
                        await load(site: site, reference: reference, episode: episode, mode: mode, language: language, provider: provider)
                    }
                }
            }
            var result: [IStreamSource] = []
            for await streams in group { result.append(contentsOf: streams) }
            return result
        }
    }

    static func reference(in html: String, id: Int, episode: Int) -> String? {
        let pattern = #"\bid:"([a-z0-9-]{1,160})",anilistId:"# + String(id)
            + #"\b[^{}<>]{0,800}\bembedId:""# + String(id) + #"",epNum:"# + String(episode) + #"\b"#
        return captures(pattern, in: html).first
    }

    private func load(site: AnimeSite, reference: String, episode: Int, mode: String, language: String?, provider: String) async -> [IStreamSource] {
        var endpoint = URLComponents(url: Self.sources, resolvingAgainstBaseURL: false)!
        endpoint.queryItems = [.init(name: "id", value: reference), .init(name: "epNum", value: String(episode)),
                               .init(name: "type", value: mode), .init(name: "providerId", value: provider)]
        guard let address = endpoint.url,
              let payload = try? await http.json(URLRequest(url: address), timeout: 8),
              let rows = payload["sources"] as? [[String: Any]] else { return [] }
        let headers = payload["headers"] as? [String: String] ?? [:]
        let referer = headers.first { $0.key.lowercased() == "referer" }.flatMap { Self.webURL($0.value) }
        let label = provider.capitalized
        var result: [IStreamSource] = []
        for (index, row) in rows.enumerated() {
            guard let address = row["url"] as? String, let url = Self.webURL(address) else { continue }
            var request = URLRequest(url: url)
            if let referer { request.setValue(referer.absoluteString, forHTTPHeaderField: "Referer") }
            // Confirm that the listed URL is a playlist rather than a player or error page.
            request.setValue("bytes=0-16383", forHTTPHeaderField: "Range")
            guard let data = try? await http.data(request, timeout: 8) else { continue }
            let playlist = String(decoding: data, as: UTF8.self)
            guard playlist.hasPrefix("#EXTM3U") else { continue }
            let height = Self.captures(#"(?im)^#EXT-X-STREAM-INF:[^\r\n]*\bRESOLUTION=\d+x(\d+)"#, in: playlist).compactMap(Int.init).max()
            let detail = height.map { "\($0)p · \(label)" } ?? "HLS · \(label)"
            result.append(IStreamSource(id: "\(site.id)|\(provider)|\(mode)|\(index)", name: site.name, detail: detail,
                                 url: url, audioLanguages: language.map { [$0] } ?? [], referer: referer))
        }
        return result
    }

    private static func webURL(_ value: String) -> URL? {
        guard let url = URL(string: value), url.scheme == "https", url.host != nil,
              url.user == nil, url.password == nil else { return nil }
        return url
    }

    private static func captures(_ pattern: String, in string: String) -> [String] {
        guard let regex = try? NSRegularExpression(pattern: pattern) else { return [] }
        return regex.matches(in: string, range: NSRange(string.startIndex..., in: string)).compactMap {
            Range($0.range(at: 1), in: string).map { String(string[$0]) }
        }
    }
}

// MARK: - AnimoResolver

struct AnimoResolver: Sendable {
    let http: HTTPClient

    func streams(site: AnimeSite, media: Media, episode: Int) async -> [IStreamSource] {
        guard episode > 0 else { return [] }
        var attempted = Set<String>()
        for title in [media.title, media.animeSearchTitle ?? media.title] {
            let slug = Self.slug(title)
            guard !slug.isEmpty, attempted.insert(slug).inserted else { continue }
            let page = site.homepage.appendingPathComponent("\(slug)-episode-\(episode)", isDirectory: true)
            guard let html = try? await load(page), !Task.isCancelled else { continue }
            let items = Self.episodeVideos(html, page: page, number: episode)
            let streams = await withTaskGroup(of: IStreamSource?.self) { group in
                for url in items {
                    group.addTask {
                        let detail: String
                        if url.pathExtension.lowercased() == "m3u8" {
                            guard let playlist = try? await load(url), playlist.hasPrefix("#EXTM3U") else { return nil }
                            let heights = Self.captures(#"(?im)^#EXT-X-STREAM-INF:[^\r\n]*\bRESOLUTION=\d+x(\d+)"#, in: playlist)
                                .compactMap(Int.init)
                            detail = heights.max().map { "\($0)p · Adaptive" } ?? "Adaptive stream"
                        } else { detail = "MP4" }
                        return IStreamSource(id: site.id + "|" + url.absoluteString, name: site.name, detail: detail, url: url)
                    }
                }
                var values: [IStreamSource] = []
                for await value in group { if let value { values.append(value) } }
                return values
            }
            if !streams.isEmpty { return streams }
        }
        return []
    }

    static func episodeVideos(_ html: String, page: URL, number: Int) -> [URL] {
        let scripts = captures(#"(?is)<script\b[^>]*\btype=["']application/ld\+json["'][^>]*>(.*?)</script\s*>"#, in: html)
        var urls = Set<URL>()
        for script in scripts {
            guard let root = (try? JSONSerialization.jsonObject(with: Data(script.utf8))) as? [String: Any],
                  let nodes = root["@graph"] as? [[String: Any]] else { continue }
            let episodeReferences = Set(nodes.compactMap { node -> String? in
                guard node["@type"] as? String == "TVEpisode", node["episodeNumber"] as? Int == number,
                      let address = node["url"] as? String, let canonical = URL(string: address),
                      canonical.scheme == page.scheme, canonical.host == page.host, canonical.path == page.path else { return nil }
                return (node["video"] as? [String: Any])?["@id"] as? String
            })
            for node in nodes {
                guard node["@type"] as? String == "VideoObject", let id = node["@id"] as? String,
                      episodeReferences.contains(id), let value = node["contentUrl"] as? String,
                      let url = URL(string: value), url.scheme == "https", url.host != nil,
                      url.user == nil, url.password == nil, ["m3u8", "mp4"].contains(url.pathExtension.lowercased()) else { continue }
                urls.insert(url)
            }
        }
        return urls.sorted { $0.absoluteString < $1.absoluteString }
    }

    private func load(_ url: URL) async throws -> String {
        let data = try await http.data(URLRequest(url: url), timeout: 8)
        return String(decoding: data, as: UTF8.self)
    }

    private static func slug(_ title: String) -> String {
        title.folding(options: .diacriticInsensitive, locale: Locale(identifier: "en_US_POSIX")).lowercased()
            .replacingOccurrences(of: #"['’]"#, with: "", options: .regularExpression)
            .replacingOccurrences(of: #"[^a-z0-9]+"#, with: "-", options: .regularExpression)
            .trimmingCharacters(in: CharacterSet(charactersIn: "-"))
    }

    private static func captures(_ pattern: String, in text: String) -> [String] {
        guard let regex = try? NSRegularExpression(pattern: pattern) else { return [] }
        return regex.matches(in: text, range: NSRange(text.startIndex..., in: text)).compactMap {
            Range($0.range(at: 1), in: text).map { String(text[$0]) }
        }
    }
}
