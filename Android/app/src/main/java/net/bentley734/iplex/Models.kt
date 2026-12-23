package net.bentley734.iplex

data class PlexPin(
    val id: Long,
    val code: String,
    val expiresIn: Int = 300,
    val createdAtMs: Long = System.currentTimeMillis(),
)

data class PlexConnection(val uri: String, val local: Boolean = false, val relay: Boolean = false)

// Tokens and authenticated URLs remain inside the native app and are never logged.
data class PlexServer(
    val id: String,
    val name: String,
    val token: String,
    val connections: List<PlexConnection>,
    val allowSync: Boolean = false,
)

data class PlexLibrary(val id: String, val title: String, val type: String)

data class LibraryItem(
    val id: String,
    val title: String,
    val type: String,
    val subtitle: String = "",
    val thumb: String = "",
    val durationMs: Long = 0,
    val parentIndex: Int = 0,
    val index: Int = 0,
    val summary: String = "",
    val key: String = "",
    val resumeMs: Long = 0,
    val queueItemId: String = "",
)

data class BrowsePage(val items: List<LibraryItem>, val total: Int, val start: Int = 0, val rawCount: Int = items.size) {
    val nextStart: Int get() = start + rawCount
    val hasMore: Boolean get() = rawCount > 0 && nextStart < total
}

data class PlayableTrack(
    val id: String,
    val title: String,
    val artist: String = "",
    val album: String = "",
    val url: String,
    val artwork: String = "",
    val durationMs: Long = 0,
    val video: Boolean = false,
    val mimeType: String = "",
    val headers: Map<String, String> = emptyMap(),
    val compatibilityUrl: String = "",
    val resumeMs: Long = 0,
    val report: ((String, Long) -> Unit)? = null,
    val eagerBuffer: Boolean = false,
    val allowDownload: Boolean = false,
    val offlineId: String = "",
    val listeningKey: String = "",
    val collectionId: String = "",
    val collectionType: String = "",
    val session: String = "",
    val queueItemId: String = "",
)

data class PlaybackState(
    val connected: Boolean = false,
    val playing: Boolean = false,
    val title: String = "",
    val artist: String = "",
    val artwork: String = "",
    val positionMs: Long = 0,
    val durationMs: Long = 0,
    val canNext: Boolean = false,
    val canPrevious: Boolean = false,
    val buffering: Boolean = false,
    val error: String = "",
)
