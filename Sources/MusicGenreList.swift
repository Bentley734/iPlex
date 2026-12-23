import SwiftUI

struct MusicGenreList: View {
    @ObservedObject var library: LibraryModel
    let open: (MusicEntry) -> Void

    var body: some View {
        LazyVStack(spacing: 0) {
            ForEach(library.entries) { genre in
                Button { open(genre) } label: {
                    HStack(spacing: 12) {
                        Image(systemName: "tag").foregroundStyle(.secondary).frame(width: 22)
                        Text(genre.title).font(.headline)
                        Spacer(minLength: 12)
                        Image(systemName: "chevron.right")
                            .font(.caption.weight(.semibold)).foregroundStyle(.secondary)
                    }
                    .padding(.horizontal, 12).padding(.vertical, 12)
                    .contentShape(Rectangle())
                    .accessibilityElement(children: .combine)
                }
                #if os(tvOS)
                .buttonStyle(.bordered)
                #else
                .buttonStyle(.plain)
                #endif
                Divider()
            }
            if library.more && !library.busy && library.message == nil {
                Color.clear.frame(height: 1).accessibilityHidden(true)
                    .id(library.entries.count)
                    .onAppear { library.loadMore() }
            }
        }
    }
}

struct MusicListeningShelf: View {
    @ObservedObject var library: LibraryModel
    var offline = false

    var body: some View {
        let points = offline ? library.downloadedListening.filter { point in
            MediaDownloads.shared.items.contains { $0.id.uuidString == point.entry.id && $0.kind == .music }
        } : library.listening
        if !points.isEmpty {
            VStack(alignment: .leading, spacing: 10) {
                Label("Continue Listening", systemImage: "play.circle.fill")
                    .font(.headline).accessibilityAddTraits(.isHeader)
                ScrollView(.horizontal) {
                    LazyHStack(spacing: 14) {
                        ForEach(points) { point in
                            ListeningCard(library: library, point: point, offline: offline)
                        }
                    }
                    .padding(.vertical, 6)
                }
                .scrollIndicators(.hidden)
                #if os(tvOS)
                .focusSection()
                #endif
            }
        }
    }
}

private struct ListeningCard: View {
    @ObservedObject var library: LibraryModel
    let point: LibraryModel.ListeningPoint
    let offline: Bool
    #if os(macOS)
    @State private var hovering = false
    @FocusState private var removing: Bool
    #endif

    var body: some View {
        HStack(spacing: 4) {
            Button { library.resumeListening(point, offline: offline) } label: {
                HStack(spacing: 10) {
                    if offline {
                        Image(systemName: "arrow.down.circle.fill").font(.title)
                    } else {
                        PlexArtwork(item: point.entry, library: library) {
                            Image(systemName: point.entry.kind.symbol)
                        }
                        .frame(width: 48, height: 48)
                        .clipShape(.rect(cornerRadius: 7))
                    }
                    VStack(alignment: .leading, spacing: 4) {
                        Text(point.entry.title).font(.headline).lineLimit(1)
                        if point.title != point.entry.title {
                            Text(point.title).font(.subheadline).foregroundStyle(.secondary).lineLimit(1)
                        }
                        Text("Resume at \(videoTime(point.seconds))").font(.caption.monospacedDigit())
                        if point.duration > 0 {
                            ProgressView(value: min(1, point.seconds / point.duration)).accessibilityLabel("Track progress")
                        }
                    }
                    #if os(tvOS)
                    .frame(width: 370, alignment: .leading)
                    #else
                    .frame(width: 168, alignment: .leading)
                    #endif
                }
                .contentShape(Rectangle())
            }
            .disabled(!offline && (library.busy || library.reconnecting))
            Button { library.dismissListening(point, offline: offline) } label: {
                Image(systemName: "xmark.circle.fill")
                    .frame(minWidth: 30, minHeight: 32)
            }
            .accessibilityLabel("Remove \(point.entry.title) from Continue Listening")
            #if os(macOS)
            .focused($removing)
            .opacity(hovering || removing ? 1 : 0)
            #endif
        }
        .buttonStyle(.bordered)
        #if os(macOS)
        .onHover { hovering = $0 }
        #endif
    }
}
