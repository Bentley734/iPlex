package net.bentley734.iplex

import android.app.Application
import androidx.lifecycle.AndroidViewModel
import androidx.lifecycle.viewModelScope
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Job
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.flow.update
import kotlinx.coroutines.launch
import kotlinx.coroutines.withTimeoutOrNull

data class LibraryState(
    val account: Boolean = false,
    val loading: Boolean = false,
    val linking: Boolean = false,
    val pin: PlexPin? = null,
    val servers: List<PlexServer> = emptyList(),
    val libraries: List<PlexLibrary> = emptyList(),
    val server: PlexServer? = null,
    val library: PlexLibrary? = null,
    val kind: String = "album",
    val query: String = "",
    val path: List<LibraryItem> = emptyList(),
    val items: List<LibraryItem> = emptyList(),
    val watching: List<LibraryItem> = emptyList(),
    val total: Int = 0,
    val nextStart: Int = 0,
    val hasMore: Boolean = false,
    val error: String = "",
)

data class AppearanceSettings(
    val oled: Boolean = false,
    val text: String = "F2F7FF",
    val accent: String = "ABE3FF",
)

class AppViewModel(application: Application) : AndroidViewModel(application) {
    private val repository = PlexRepository(application)
    internal val stream = StreamModel(application, repository, viewModelScope)
    private val preferences = application.getSharedPreferences("appearance", 0)
    private val mutableState = MutableStateFlow(LibraryState(account = repository.hasAccount))
    val state = mutableState.asStateFlow()
    private val mutableAppearance = MutableStateFlow(AppearanceSettings(
        oled = preferences.getBoolean("oled", false),
        text = preferences.getString("text", "F2F7FF") ?: "F2F7FF",
        accent = preferences.getString("accent", "ABE3FF") ?: "ABE3FF",
    ))
    val appearance = mutableAppearance.asStateFlow()
    private var request: Job? = null
    private var linking: Job? = null
    private var requestGeneration = 0L

    private var watchingJob: Job? = null
    init {
        if (repository.hasAccount) refreshServers()
        viewModelScope.launch { repository.changed.collect { refreshWatching() } }
    }

    private fun refreshWatching() {
        watchingJob?.cancel()
        val snapshot = state.value
        val library = snapshot.library ?: return
        if (library.type !in listOf("movie", "show") || snapshot.server == null) return
        watchingJob = viewModelScope.launch {
            try {
                val rows = repository.watching(library)
                mutableState.update { if (it.server == snapshot.server && it.library == library) it.copy(watching = rows) else it }
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { /* Library browsing remains available. */ }
        }
    }

    fun dismiss(item: LibraryItem) {
        watchingJob?.cancel()
        runRequest {
            repository.dismiss(item)
            mutableState.update { it.copy(watching = it.watching.filterNot { row -> row.id == item.id }) }
        }
    }

    fun setAppearance(value: AppearanceSettings) {
        if (!HEX.matches(value.text) || !HEX.matches(value.accent)) return
        mutableAppearance.value = value
        preferences.edit().putBoolean("oled", value.oled)
            .putString("text", value.text).putString("accent", value.accent).apply()
    }

    fun beginLink() {
        linking?.cancel()
        request?.cancel()
        mutableState.update { it.copy(linking = true, loading = false, pin = null, error = "") }
        linking = viewModelScope.launch {
            try {
                val pin = repository.beginLink()
                mutableState.update { it.copy(pin = pin) }
                val connected = withTimeoutOrNull(pin.expiresIn.toLong() * 1000) {
                    while (!repository.pollLink(pin)) delay(2000)
                    true
                } ?: false
                mutableState.update { it.copy(linking = false, pin = null, account = connected,
                    error = if (connected) "" else "This Plex code expired. Connect again for a new code.") }
                if (connected) refreshServers()
            } catch (error: CancellationException) {
                throw error
            } catch (error: Exception) {
                mutableState.update { it.copy(linking = false, pin = null, error = friendly(error)) }
            }
        }
    }

    fun cancelLink() {
        linking?.cancel()
        mutableState.update { it.copy(linking = false, pin = null, error = "") }
    }

    fun disconnect() {
        linking?.cancel()
        request?.cancel()
        requestGeneration++
        watchingJob?.cancel()
        stream.close()
        repository.disconnect()
        mutableState.value = LibraryState()
    }

    fun refreshServers() {
        runRequest {
            val servers = repository.servers()
            mutableState.update { it.copy(account = true, servers = servers) }
            val selected = servers.firstOrNull { it.id == repository.preferredServerId }
                ?: servers.singleOrNull()
            if (selected != null) loadServer(selected)
        }
    }

    fun selectServer(server: PlexServer) = runRequest { loadServer(server) }

    private suspend fun loadServer(server: PlexServer) {
        watchingJob?.cancel()
        stream.close()
        mutableState.update { it.copy(server = null, library = null, watching = emptyList(), libraries = emptyList(),
            path = emptyList(), items = emptyList(), query = "", hasMore = false) }
        val libraries = repository.selectServer(server)
        val selected = libraries.firstOrNull { it.id == repository.preferredLibraryId } ?: libraries.firstOrNull()
        mutableState.update { it.copy(server = server, libraries = libraries, library = selected,
            kind = defaultKind(selected), total = 0, nextStart = 0) }
        if (selected != null) {
            repository.setSelectedLibrary(selected)
            fetchPage(false)
        }
    }

    fun selectLibrary(library: PlexLibrary) {
        repository.setSelectedLibrary(library)
        mutableState.update { it.copy(library = library, watching = emptyList(), kind = defaultKind(library),
            path = emptyList(), items = emptyList(), query = "", hasMore = false) }
        loadPage()
    }

    fun selectKind(kind: String) {
        mutableState.update { it.copy(kind = kind, path = emptyList(), items = emptyList(), query = "", hasMore = false) }
        loadPage()
    }

    fun search(query: String) {
        mutableState.update { it.copy(query = query.trim(), items = emptyList(), hasMore = false) }
        loadPage()
    }

    fun open(item: LibraryItem) {
        mutableState.update { it.copy(path = it.path + item, items = emptyList(), query = "", hasMore = false) }
        loadPage()
    }

    fun back(): Boolean {
        if (state.value.path.isEmpty()) return false
        mutableState.update { it.copy(path = it.path.dropLast(1), items = emptyList(), query = "", hasMore = false) }
        loadPage()
        return true
    }

    fun loadPage(append: Boolean = false) = runRequest { fetchPage(append) }

    private suspend fun fetchPage(append: Boolean) {
        val snapshot = state.value
        val library = snapshot.library ?: return
        val start = if (append) snapshot.nextStart else 0
        val parent = snapshot.path.lastOrNull()
        if (!append && parent == null && snapshot.query.isBlank()) refreshWatching()
        val page = if (parent == null) repository.browse(library, snapshot.kind, start, snapshot.query)
            else repository.children(parent, start)
        mutableState.update {
            // A library can change between pages. Keep grid keys unique while
            // retaining intentional repeated track entries in playlists.
            val seen = hashSetOf<String>()
            val merged = ((if (append) it.items else emptyList()) + page.items).filter { item ->
                item.type == "track" || seen.add("${item.type}:${item.id}")
            }
            it.copy(items = merged, total = page.total, nextStart = page.nextStart, hasMore = page.hasMore)
        }
    }

    fun preparePlayback(item: LibraryItem, ready: (List<PlayableTrack>, Int) -> Unit) {
        runRequest {
            // Queue the full album or playlist when a row in it is selected.
            val parent = state.value.path.lastOrNull()?.takeIf { it.type in listOf("album", "playlist") }
            val tracks = repository.playable(parent ?: item)
            require(tracks.isNotEmpty()) { "No playable files were found for this title." }
            val index = if (parent == null) 0 else tracks.indexOfFirst {
                if (item.queueItemId.isNotEmpty()) it.queueItemId == item.queueItemId else it.id == item.id
            }.coerceAtLeast(0)
            ready(tracks, index)
        }
    }

    internal fun resumeMusic(point: ListeningPoint, ready: (List<PlayableTrack>, Int, Long) -> Unit) = runRequest {
        val tracks = repository.playable(LibraryItem(point.parent, point.title, point.type))
        val index = point.index(tracks)
        require(index >= 0) { "This track has left the collection." }
        ready(tracks, index, point.position)
    }

    private fun runRequest(block: suspend () -> Unit) {
        request?.cancel()
        val generation = ++requestGeneration
        request = viewModelScope.launch {
            mutableState.update { it.copy(loading = true, error = "") }
            try { block() }
            catch (error: CancellationException) { throw error }
            catch (error: Exception) {
                if (generation == requestGeneration) mutableState.update {
                    if (repository.hasAccount) it.copy(error = friendly(error))
                    else LibraryState(error = friendly(error))
                }
            }
            finally { if (generation == requestGeneration) mutableState.update { it.copy(loading = false) } }
        }
    }

    companion object {
        private val HEX = Regex("[0-9A-Fa-f]{6}")
        fun defaultKind(library: PlexLibrary?) = when (library?.type) {
            "movie" -> "movie"
            "show" -> "show"
            else -> "album"
        }
        private fun friendly(error: Exception): String = error.localizedMessage
            ?.takeIf { it.isNotBlank() } ?: "This request could not be completed. Please try again."
    }
}
