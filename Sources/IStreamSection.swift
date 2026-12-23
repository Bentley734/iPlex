import SwiftUI

private struct StreamBookmark: Codable {
    var media: Media
    var episode: Episode?
    var seconds: Double
}

@MainActor private final class StreamShelf: ObservableObject {
    @Published private(set) var watchlist: [Media] = []
    @Published private(set) var recent: [StreamBookmark] = []
    @Published var websites = WebsiteSource.defaults
    @Published var disabledAnime = Set<String>()
    @Published var addons: [Addon] = []
    let sites = AnimeSite.load()
    private var scope = ""
    private let defaults = UserDefaults.standard

    init() {
        websites = WebsiteSource.restoring(load("iStream.websites") ?? [])
        disabledAnime = load("iStream.disabledAnime") ?? []
        addons = load("iStream.addons") ?? []
    }

    private func load<T: Decodable>(_ key: String) -> T? {
        defaults.data(forKey: key).flatMap { try? JSONDecoder().decode(T.self, from: $0) }
    }

    private func save<T: Encodable>(_ value: T, _ key: String) {
        if let data = try? JSONEncoder().encode(value) { defaults.set(data, forKey: key) }
    }

    func configure(_ login: String) {
        scope = login.isEmpty ? "local" : login
        watchlist = load("iStream.watchlist." + scope) ?? []
        recent = load("iStream.recent." + scope) ?? []
    }

    func saveSettings() {
        save(websites, "iStream.websites")
        save(disabledAnime, "iStream.disabledAnime")
        save(addons, "iStream.addons")
    }

    // Re-fetch episode lists and signed links when opening a saved title.
    private func compact(_ media: Media) -> Media {
        var item = media
        item.episodes = []
        item.summary = String(item.summary.prefix(400))
        return item
    }

    func toggle(_ media: Media) {
        if watchlist.contains(where: { $0.key == media.key }) { watchlist.removeAll { $0.key == media.key } }
        else { watchlist.insert(compact(media), at: 0) }
        save(watchlist, "iStream.watchlist." + scope)
    }

    func remember(_ media: Media, _ episode: Episode?, seconds: Double, completed: Bool) {
        guard completed || (seconds.isFinite && seconds >= 5) else { return }
        recent.removeAll { $0.media.key == media.key }
        if !completed {
            recent.insert(StreamBookmark(media: compact(media), episode: episode, seconds: seconds), at: 0)
            recent = Array(recent.prefix(50))
        }
        save(recent, "iStream.recent." + scope)
    }

    var anime: AnimeProvider { AnimeProvider(sites: sites.filter { !disabledAnime.contains($0.id) }) }
    var provider: StreamingProvider { StreamingProvider(addons: AddonProvider(addons: addons), websites: websites) }
}

private enum StreamPage: String, CaseIterable {
    case movies = "Movies", shows = "TV Shows", anime = "Anime", saved = "Watchlist"
    case recent = "Continue Watching", settings = "Settings"
    var catalog: Bool { self == .movies || self == .shows || self == .anime }
    var type: String { self == .movies ? "movie" : "series" }
}

struct IStreamSection: View {
    @ObservedObject var library: LibraryModel
    let openSettings: () -> Void
    @StateObject private var shelf = StreamShelf()
    @State private var page = StreamPage.movies
    @State private var selected: Media?
    @State private var query = ""
    @State private var plexCatalog = false
    @State private var category = MovieCategory.all
    @State private var titles: [Media] = []
    @State private var pending = false
    @State private var message = ""
    @State private var pageIndex = 0
    @State private var more = false
    @State private var retry = 0

    private var server: String { library.videoServerReady ? library.serverID : "" }
    private var account: String { library.service.videoWatchScope }
    private var usingPlex: Bool { plexCatalog && (page == .movies || page == .shows) }
    private var browseKey: [String] {
        [page.rawValue, query, category.rawValue, usingPlex ? server + "plex" : "public", String(retry)]
    }
    private var items: [Media] {
        if page == .saved { return shelf.watchlist }
        if page == .recent { return shelf.recent.map(\.media) }
        return titles
    }

    var body: some View {
        VStack(alignment: .leading, spacing: 12) {
            HStack {
                Text(library.sectionName(.iStream)).font(.largeTitle.bold())
                Spacer()
                if !server.isEmpty, let connected = library.servers.first(where: { $0.id == server }) {
                    Label(connected.name, systemImage: "server.rack").foregroundStyle(.secondary).lineLimit(1)
                }
            }
            ScrollView(.horizontal) {
                HStack {
                    ForEach(StreamPage.allCases, id: \.self) { tab in
                        Button(tab.rawValue) {
                            if tab != page { query = ""; page = tab }
                            selected = nil
                        }
                        .tint(tab == page ? Color.accentColor : Color.secondary)
                        .accessibilityAddTraits(tab == page ? [.isSelected] : [])
                    }
                }.padding(.vertical, 5)
            }.scrollIndicators(.hidden).buttonStyle(.bordered)
            if let selected {
                IStreamDetails(item: selected, server: server, service: library.service,
                               shelf: shelf, pauseMusic: library.player.pause, back: { self.selected = nil })
                    .id([selected.key, server, account])
            } else if page == .settings {
                IStreamSettings(shelf: shelf, openSettings: openSettings)
            } else {
                if page.catalog { searchControls }
                catalog
            }
        }
        .padding(18)
        .frame(maxWidth: .infinity, maxHeight: .infinity, alignment: .topLeading)
        .onChange(of: account, initial: true) { _, value in
            shelf.configure(value)
            selected = nil
        }
        .onChange(of: server) { _, _ in if selected?.provider == "plex" { selected = nil } }
        .onChange(of: browseKey) { _, _ in pageIndex = 0 }
        .task(id: browseKey + [String(pageIndex)]) { await browse() }
    }

    private var searchControls: some View {
        VStack(alignment: .leading) {
            TextField("Search " + page.rawValue, text: $query).textFieldStyle(.automatic)
            if page != .anime {
                HStack {
                    Picker("Browse", selection: $plexCatalog) {
                        Text("Discover").tag(false)
                        Text("Plex Library").tag(true)
                    }
                    .labelsHidden()
                    .pickerStyle(.segmented)
                    if page == .movies && !usingPlex && query.isEmpty {
                        Picker("Genre", selection: $category) {
                            ForEach(MovieCategory.allCases) { value in Text(value.label).tag(value) }
                        }.labelsHidden().frame(maxWidth: 205)
                    }
                }
            }
        }
    }

    private var catalog: some View {
        ScrollView {
            if !message.isEmpty && page.catalog {
                Text(message).foregroundStyle(.secondary)
                Button("Try Again") { retry += 1 }
            } else if !pending && items.isEmpty {
                Text(page == .saved ? "Add a title to your watchlist from its details." :
                    page == .recent ? "Partially watched titles appear here." : "No matching titles.")
                    .foregroundStyle(.secondary).padding()
            }
            LazyVGrid(columns: [GridItem(.adaptive(minimum: posterWidth), spacing: 16)], spacing: 20) {
                ForEach(items, id: \.key) { media in
                    VStack(alignment: .leading) {
                        Button { selected = media } label: {
                            VStack(alignment: .leading, spacing: 6) {
                                poster(media)
                                    .aspectRatio(2 / 3, contentMode: .fit)
                                    .clipShape(RoundedRectangle(cornerRadius: 12))
                                Text(media.title).font(.headline).lineLimit(2)
                                Text(media.year).font(.caption).foregroundStyle(.secondary)
                            }
                        }.buttonStyle(.plain)
                        if page == .recent {
                            Button("Remove", systemImage: "xmark.circle") {
                                shelf.remember(media, nil, seconds: 0, completed: true)
                            }.font(.caption)
                        }
                    }.padding(5)
                }
            }.padding(6)
            if pending && page.catalog { ProgressView("Loading titles…") }
            if more && !pending && page.catalog { Button("Load More") { pageIndex += 1 } }
        }.scrollIndicators(.hidden)
    }

    private var posterWidth: CGFloat {
        #if os(tvOS)
        return 220
        #else
        return 132
        #endif
    }

    @ViewBuilder private func poster(_ media: Media) -> some View {
        if let section = media.plexSection, media.plexServer == server, media.plexScope == account {
            PlexVideoPoster(path: media.plexThumb, server: server, section: section, service: library.service, icon: "film")
        } else {
            Color.secondary.opacity(0.12).overlay {
                AsyncImage(url: media.poster?.scheme == "https" ? media.poster : nil) { phase in
                    if let image = phase.image { image.resizable().scaledToFill() }
                    else { Image(systemName: "film").font(.title) }
                }
            }.clipped()
        }
    }

    @MainActor private func browse() async {
        pending = false
        message = ""
        more = false
        guard page.catalog else { return }
        let index = pageIndex
        if index == 0 { titles = [] }
        pending = true
        do {
            if !query.isEmpty { try await Task.sleep(for: .milliseconds(350)) }
            let results: [Media]
            let hasMore: Bool
            if page == .anime {
                let result = try await shelf.anime.page(query: query, number: index + 1)
                results = result.items
                hasMore = result.hasMore
            } else if usingPlex {
                guard !server.isEmpty else { throw PlexServiceError("Connect a server in iPlex Settings.") }
                results = try await library.service.streamCatalog(server: server, type: page.type, query: query, offset: index * 100)
                hasMore = results.count == 100
            } else {
                results = try await shelf.provider.addons.catalog(type: page.type, query: query, movieCategory: category)
                hasMore = false
            }
            try Task.checkCancellation()
            var seen = Set(titles.map(\.key))
            titles += results.filter { seen.insert($0.key).inserted }
            more = hasMore
        } catch {
            if !Task.isCancelled { message = "Couldn’t load titles. Check your connection and the selected library." }
        }
        if !Task.isCancelled { pending = false }
    }
}

private struct IStreamDetails: View {
    let item: Media
    let server: String
    let service: PlexService
    @ObservedObject var shelf: StreamShelf
    let pauseMusic: () -> Void
    let back: () -> Void

    @State private var resolved: Media?
    @State private var episodeID = ""
    @State private var matches: [IStreamPlexMatch] = []
    @State private var external: [IStreamSource] = []
    @State private var status = "Loading details…"
    @State private var playback: Session?
    @State private var refresh = 0
    @State private var started = false
    @AppStorage("iStream.language") private var language = AudioLanguage.all
    @AppStorage("iStream.unknownAudio") private var unknownAudio = true
    @AppStorage(PlaybackQuality.autoPlayPreferenceKey) private var autoplay = false

    private enum Session: Identifiable {
        case plex(IStreamPlexMatch)
        case external(IStreamSource)
        var id: String {
            switch self {
            case .plex(let match): return "plex/" + match.id
            case .external(let source): return "external/" + source.id
            }
        }
    }

    private var media: Media { resolved ?? item }
    private var episode: Episode? { media.episodes.first { $0.id == episodeID } }
    private var saved: Bool { shelf.watchlist.contains { $0.key == item.key } }
    private var bookmark: StreamBookmark? { shelf.recent.first { $0.media.key == item.key } }
    private var title: String {
        guard let episode else { return item.title }
        return "\(item.title) · S\(episode.season) E\(episode.episode)"
    }

    var body: some View {
        VStack(alignment: .leading) {
            HStack {
                Button("Back", systemImage: "chevron.left", action: back)
                Spacer()
                Button(saved ? "Remove from Watchlist" : "Add to Watchlist", systemImage: saved ? "bookmark.fill" : "bookmark") {
                    shelf.toggle(media)
                }
            }.buttonStyle(.bordered)
            ScrollView {
                VStack(alignment: .leading, spacing: 14) {
                    Text(item.title).font(.title.bold())
                    if !media.year.isEmpty { Text(media.year).foregroundStyle(.secondary) }
                    if !media.summary.isEmpty { Text(media.summary).lineLimit(4) }
                    if !media.episodes.isEmpty {
                        Picker("Episode", selection: $episodeID) {
                            ForEach(media.episodes) { ep in
                                Text("S\(ep.season) E\(ep.episode) · \(ep.title)").tag(ep.id)
                            }
                        }
                    }
                    if let bookmark, bookmark.episode?.id == episode?.id {
                        Text("Resume at " + Self.time(bookmark.seconds)).foregroundStyle(.secondary)
                    }
                    HStack {
                        Text("Available Streams").font(.headline)
                        Spacer()
                        Button("Refresh", systemImage: "arrow.clockwise") { resolved = nil; refresh += 1 }
                    }
                    if !status.isEmpty { Text(status).foregroundStyle(.secondary) }
                    // Render server matches separately. A provider name or resolution can never displace Plex.
                    ForEach(matches) { match in
                        HStack {
                            Button { start(.plex(match)) } label: {
                                Label("Plex · " + match.libraryName + " · " + match.item.title, systemImage: "play.fill")
                                    .frame(maxWidth: .infinity, alignment: .leading)
                            }.buttonStyle(.borderedProminent)
                            Button("Download", systemImage: "arrow.down.circle") {
                                MediaDownloads.shared.downloadVideo(service: service, server: match.server, section: match.section, item: match.item)
                                status = "Added to Downloads."
                            }.labelStyle(.iconOnly)
                        }
                    }
                    ForEach(external, id: \.url) { stream in
                        HStack {
                            Button { start(.external(stream)) } label: {
                                Label(stream.name + " · " + stream.detail, systemImage: "play.circle")
                                    .frame(maxWidth: .infinity, alignment: .leading)
                            }.buttonStyle(.bordered)
                            if let ext = stream.downloadableExtension {
                                Button("Download", systemImage: "arrow.down.circle") {
                                    let name = title
                                    MediaDownloads.shared.start(title: name, detail: stream.name, kind: episode == nil ? .movie : .episode) {
                                        [.init(url: stream.url, title: name, format: ext, referer: stream.referer, publicVideo: true)]
                                    }
                                    status = "Added to Downloads."
                                }.labelStyle(.iconOnly)
                            }
                        }
                    }
                    #if !os(tvOS)
                    if media.provider == "anime" {
                        Menu("Open in Browser", systemImage: "safari") {
                            ForEach(shelf.anime.sites) { site in
                                Link(site.name, destination: site.link(title: media.animeSearchTitle ?? media.title))
                            }
                        }
                    }
                    #endif
                }.frame(maxWidth: .infinity, alignment: .leading).padding(8)
            }.scrollIndicators(.hidden)
        }
        .task(id: refresh) { await loadDetails() }
        .task(id: [resolved?.key ?? "", episodeID, String(refresh)]) {
            if let resolved { await findSources(resolved) }
        }
        #if os(macOS)
        .sheet(item: $playback, content: player)
        #else
        .fullScreenCover(item: $playback, content: player)
        #endif
        #if os(tvOS)
        .onExitCommand(perform: back)
        #endif
    }

    private static func time(_ seconds: Double) -> String {
        let total = Int(seconds)
        return String(format: "%d:%02d", total / 60, total % 60)
    }

    @ViewBuilder private func player(_ session: Session) -> some View {
        switch session {
        case .plex(let match):
            PlexVideoSession(item: match.item, server: match.server, section: match.section,
                             service: service, pauseMusic: pauseMusic)
                .onDisappear {
                    if let record = VideoWatchStore.shared.record(server: service.videoWatchScope + ":" + match.server,
                                                                  library: match.section, id: match.item.id) {
                        shelf.remember(media, episode, seconds: record.seconds, completed: record.watched)
                    }
                }
        case .external(let source):
            OfflineVideoSheet(title: title, url: source.url,
                              startAt: bookmark?.episode?.id == episode?.id ? bookmark?.seconds ?? 0 : 0,
                              progress: { seconds, ended in shelf.remember(media, episode, seconds: seconds, completed: ended) },
                              streamReferer: source.referer, streamAudioLanguage: language.rawValue)
        }
    }

    private func start(_ session: Session) {
        started = true
        pauseMusic()
        playback = session
    }

    @MainActor private func loadDetails() async {
        status = "Loading details…"
        resolved = nil
        matches = []
        external = []
        do {
            let detail: Media
            if item.provider == "anime" { detail = try await shelf.anime.details(item) }
            else if item.provider == "plex" { detail = try await service.streamDetails(server: server, media: item) }
            else { detail = try await shelf.provider.details(item) }
            try Task.checkCancellation()
            let lastID = episodeID.isEmpty ? bookmark?.episode?.id : episodeID
            episodeID = detail.episodes.first { $0.id == lastID }?.id ?? detail.episodes.first?.id ?? ""
            resolved = detail
        } catch {
            if !Task.isCancelled {
                if item.type == "movie" && item.provider != "plex" { resolved = item }
                else { status = "Couldn’t load details. Check your connection and try again." }
            }
        }
    }

    @MainActor private func findSources(_ detail: Media) async {
        matches = []
        external = []
        started = false
        let selected = episode
        guard detail.type == "movie" || selected != nil else { status = "No episodes are available."; return }
        status = "Checking sources…"
        var report = StreamReport()
        let updates = detail.provider == "anime" ? shelf.anime.reports(detail, episode: selected)
            : shelf.provider.reports(detail, episode: selected)
        if !server.isEmpty {
            let found = try? await service.streamMatches(server: server, media: detail, episode: selected)
            guard !Task.isCancelled, server == service.status.selectedServerID else { return }
            matches = found ?? []
            if autoplay, !started, let first = matches.first { start(.plex(first)) }
        }
        for await update in updates {
            guard !Task.isCancelled else { return }
            report.merge(update)
            external = PlaybackQuality.ordered(report.streams.filter { stream in
                guard let scheme = stream.url.scheme, ["http", "https"].contains(scheme),
                      stream.url.host != nil, stream.url.user == nil, stream.url.password == nil else { return false }
                return language.matches(stream, includeUnknown: unknownAudio)
            })
        }
        guard !Task.isCancelled else { return }
        status = matches.isEmpty && external.isEmpty ? "No matches. Check your server or enable more sources in iStream Settings." : ""
        if autoplay && !started && matches.isEmpty, let first = external.first { start(.external(first)) }
    }
}

private struct IStreamSettings: View {
    @ObservedObject var shelf: StreamShelf
    let openSettings: () -> Void
    @AppStorage("iStream.language") private var language = AudioLanguage.all
    @AppStorage("iStream.unknownAudio") private var unknownAudio = true
    @AppStorage(PlaybackQuality.autoPlayPreferenceKey) private var autoplay = false
    @State private var manifest = ""
    @State private var message = ""
    @State private var installing = false

    var body: some View {
        ScrollView {
            VStack(alignment: .leading, spacing: 16) {
                Text("Playback").font(.title2.bold())
                Text("Matching versions from the server selected in iPlex Settings appear first.")
                Button("Open iPlex Settings", action: openSettings)
                Toggle("Autoplay Plex first, then other sources by quality", isOn: $autoplay)
                Picker("Audio language", selection: $language) {
                    ForEach(AudioLanguage.allCases) { lang in Text(lang.label).tag(lang) }
                }
                Toggle("Include streams with unknown audio language", isOn: $unknownAudio)
                Divider()
                Text("Streaming Add-ons").font(.title2.bold())
                TextField("HTTPS manifest URL", text: $manifest)
                Button(installing ? "Checking…" : "Add Source") {
                    Task { await install() }
                }.disabled(manifest.isEmpty || installing)
                if !message.isEmpty { Text(message).foregroundStyle(.secondary) }
                ForEach(shelf.addons) { addon in
                    HStack {
                        Text(addon.name)
                        Spacer()
                        Button("Remove") { shelf.addons.removeAll { $0.id == addon.id }; shelf.saveSettings() }
                    }
                }
                Divider()
                Text("Websites").font(.title2.bold())
                ForEach($shelf.websites) { $source in
                    Toggle(source.name, isOn: $source.enabled)
                        .onChange(of: source.enabled) { _, _ in shelf.saveSettings() }
                }
                Divider()
                Text("Anime Sources").font(.title2.bold())
                ForEach(shelf.sites) { site in
                    #if os(tvOS)
                    if site.adapter != nil { siteToggle(site) }
                    #else
                    siteToggle(site)
                    #endif
                }
            }.padding(10)
        }.scrollIndicators(.hidden)
    }

    private func siteToggle(_ site: AnimeSite) -> some View {
        Toggle(site.name + (site.adapter == nil ? " · Browser" : ""), isOn: Binding(
            get: { !shelf.disabledAnime.contains(site.id) },
            set: { enabled in
                if enabled { shelf.disabledAnime.remove(site.id) } else { shelf.disabledAnime.insert(site.id) }
                shelf.saveSettings()
            }))
    }

    @MainActor private func install() async {
        installing = true
        defer { installing = false }
        do {
            let addon = try await shelf.provider.addons.install(manifest)
            shelf.addons.removeAll { $0.id == addon.id }
            shelf.addons.append(addon)
            shelf.saveSettings()
            manifest = ""
            message = "Source added."
        } catch { message = "Couldn’t install this source. Enter an HTTPS streaming manifest URL." }
    }
}
