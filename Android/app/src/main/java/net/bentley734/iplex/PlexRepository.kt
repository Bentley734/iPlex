package net.bentley734.iplex

import android.content.Context
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch
import kotlinx.coroutines.sync.withLock
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.suspendCancellableCoroutine
import org.json.JSONArray
import org.json.JSONObject
import org.json.JSONTokener
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.net.URLEncoder
import java.util.UUID
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicLong
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

/** Native Plex API boundary. Account and server tokens are never exposed to web content. */
class PlexRepository(context: Context) {
    private val credentials = CredentialStore(context)
    private val preferences = context.applicationContext.getSharedPreferences("plex-selection", Context.MODE_PRIVATE)
    private val clientIdentifier = credentials.clientIdentifier
    private val selectionGeneration = AtomicLong()
    private val linkGeneration = AtomicLong()
    @Volatile private var activePinId = 0L
    @Volatile private var account = credentials.accountToken().orEmpty()
    @Volatile private var availableServers = emptyMap<String, PlexServer>()
    @Volatile private var availableLibraries = emptyList<PlexLibrary>()
    @Volatile private var selectedBase = ""
    @Volatile var selectedServer: PlexServer? = null
        private set
    @Volatile var selectedLibrary: PlexLibrary? = null
        private set
    val hasAccount: Boolean get() = account.isNotEmpty()
    val preferredServerId: String get() = preferences.getString("server", "").orEmpty()
    val preferredLibraryId: String
        get() = preferences.getString("library." + (selectedServer?.id ?: preferredServerId), "").orEmpty()

    suspend fun beginLink(): PlexPin {
        val generation = linkGeneration.incrementAndGet()
        activePinId = 0
        val root = request("https://plex.tv/api/v2/pins?strong=false", "POST", limit = 256 * 1024) as? JSONObject
            ?: throw IOException("Plex returned an invalid link code.")
        val pin = PlexJson.pin(root)
        if (generation != linkGeneration.get()) throw CancellationException("A newer Plex link was requested.")
        activePinId = pin.id
        return pin
    }

    suspend fun pollLink(pin: PlexPin): Boolean {
        require(pin.id > 0 && PlexJson.shortCode.matches(pin.code)) { "Invalid Plex link request." }
        if (pin.id != activePinId) throw CancellationException("This Plex link was replaced.")
        if (System.currentTimeMillis() - pin.createdAtMs >= pin.expiresIn * 1000L) {
            throw IOException("The Plex link code expired. Get a new code to continue.")
        }
        val root = try {
            request("https://plex.tv/api/v2/pins/${pin.id}", limit = 256 * 1024) as? JSONObject
                ?: throw IOException("Plex returned an invalid link response.")
        } catch (error: PlexHttpException) {
            if (error.status == 404 || error.status == 410) throw IOException("The Plex link code expired. Get a new code to continue.")
            throw error
        }
        if (root.optLong("id") != pin.id) throw IOException("Plex returned an unrelated link response.")
        val token = root.optString("authToken").takeUnless { it == "null" }.orEmpty()
        if (token.isEmpty()) {
            if (root.has("expiresIn") && root.optInt("expiresIn") <= 0) throw IOException("The Plex link code expired. Get a new code to continue.")
            return false
        }
        if (!PlexJson.validToken(token)) throw IOException("Plex returned an invalid account credential.")
        currentCoroutineContext().ensureActive()
        if (pin.id != activePinId) throw CancellationException("This Plex link was replaced.")
        credentials.saveAccountToken(token)
        account = token
        activePinId = 0
        return true
    }

    suspend fun servers(): List<PlexServer> {
        if (!hasAccount) throw IOException("Connect your Plex account first.")
        val rows = try {
            request("https://clients.plex.tv/api/v2/resources?includeHttps=1&includeRelay=1&includeIPv6=1", token = account) as? JSONArray
                ?: throw IOException("Plex returned an invalid server list.")
        } catch (error: PlexHttpException) {
            if (error.status == 401) disconnect()
            throw error
        }
        val servers = PlexJson.servers(rows)
        currentCoroutineContext().ensureActive()
        availableServers = servers.associateBy { it.id }
        return servers
    }

    suspend fun selectServer(server: PlexServer): List<PlexLibrary> {
        val trusted = availableServers[server.id] ?: throw IOException("Choose a server from your Plex account.")
        val generation = selectionGeneration.incrementAndGet()
        var lastError: IOException? = null
        for (connection in trusted.connections) {
            currentCoroutineContext().ensureActive()
            try {
                val result = request(connection.uri.trimEnd('/') + "/library/sections", token = trusted.token, timeoutMs = 8000) as? JSONObject
                    ?: throw IOException("Plex returned an invalid library list.")
                val libraries = PlexJson.libraries(result)
                currentCoroutineContext().ensureActive()
                if (generation != selectionGeneration.get()) throw CancellationException("The Plex server selection changed.")
                selectedServer = trusted
                selectedBase = connection.uri.trimEnd('/')
                availableLibraries = libraries
                selectedLibrary = libraries.firstOrNull { it.id == preferredLibraryId } ?: libraries.singleOrNull()
                preferences.edit().putString("server", trusted.id).apply()
                selectedLibrary?.let { setSelectedLibrary(it) }
                return libraries
            } catch (error: IOException) {
                lastError = error
            }
        }
        throw IOException("Could not reach this Plex server over HTTPS. Check its secure connection settings.", lastError)
    }

    fun setSelectedLibrary(library: PlexLibrary) {
        val trusted = availableLibraries.firstOrNull { it.id == library.id && it.type == library.type }
            ?: throw IllegalArgumentException("Choose a library from the selected server.")
        if (selectedLibrary?.id != trusted.id) selectionGeneration.incrementAndGet()
        selectedLibrary = trusted
        selectedServer?.let { preferences.edit().putString("library.${it.id}", trusted.id).apply() }
    }

    suspend fun browse(library: PlexLibrary, kind: String = "album", start: Int = 0, query: String = ""): BrowsePage {
        requireLibrary(library)
        require(start in 0..1_000_000)
        val normalized = kind.removeSuffix("s")
        val localPaging = normalized == "genre" || normalized == "playlist"
        val type = mapOf("artist" to "8", "album" to "9", "track" to "10", "movie" to "1", "show" to "2", "episode" to "4")[normalized]
        val path: String
        val filters = linkedMapOf<String, String>()
        when (normalized) {
            "genre" -> { path = "/library/sections/${library.id}/genre"; filters["type"] = "9" }
            "playlist" -> { path = "/playlists"; filters["type"] = "15"; filters["playlistType"] = "audio" }
            else -> {
                require(type != null) { "Unsupported Plex library category." }
                path = "/library/sections/${library.id}/all"
                filters["type"] = type
                filters["sort"] = "titleSort:asc"
                if (query.isNotBlank()) filters["title"] = query.trim().take(120)
            }
        }
        if (!localPaging) {
            filters["X-Plex-Container-Start"] = start.toString()
            filters["X-Plex-Container-Size"] = PAGE_SIZE.toString()
        }
        val root = serverRequest(path, filters)
        val page = PlexJson.page(root, if (normalized == "playlist") null else library.id, normalized, if (localPaging) 0 else start)
        if (!localPaging) return authenticatedImages(page)
        val matching = page.items.filter { it.title.contains(query.trim(), ignoreCase = true) }
        return authenticatedImages(BrowsePage(matching.drop(start).take(PAGE_SIZE), matching.size, start))
    }

    suspend fun children(item: LibraryItem, start: Int = 0): BrowsePage {
        require(start in 0..1_000_000)
        val library = selectedLibrary ?: throw IOException("Choose a Plex library first.")
        if (item.type == "genre") {
            require(PlexJson.numericId.matches(item.id.removePrefix("genre:")))
            return authenticatedImages(PlexJson.page(serverRequest("/library/sections/${library.id}/all", mapOf(
                "type" to "9", "genre" to item.id.removePrefix("genre:"), "sort" to "titleSort:asc",
                "X-Plex-Container-Start" to start.toString(), "X-Plex-Container-Size" to PAGE_SIZE.toString(),
            )), library.id, "album", start))
        }
        require(PlexJson.numericId.matches(item.id))
        val expected = when (item.type) { "artist" -> "album"; "show" -> "season"; "season" -> "episode"; else -> "track" }
        val path = if (item.type == "playlist") "/playlists/${item.id}/items" else "/library/metadata/${item.id}/children"
        return authenticatedImages(PlexJson.page(serverRequest(path, mapOf(
            "X-Plex-Container-Start" to start.toString(), "X-Plex-Container-Size" to PAGE_SIZE.toString(),
        )), if (item.type == "playlist") null else library.id, expected, start))
    }

    internal suspend fun linkedSources(title: StreamTitle, episode: StreamEpisode?): List<StreamSource> {
        val linked = selectedServer ?: return emptyList()
        if (!hasAccount || title.series != (episode != null)) return emptyList()
        val kind = if (title.series) "show" else "movie"
        val result = mutableListOf<StreamSource>()
        for (library in availableLibraries.filter { it.type == kind }.sortedByDescending { it == selectedLibrary }) {
            try {
                val candidates = mutableListOf<JSONObject>()
                for (name in listOf(title.name, title.original).distinct().filter(String::isNotBlank)) {
                    val response = serverRequest("/library/sections/${library.id}/all", mapOf(
                        "title" to name, "includeGuids" to "1", "X-Plex-Container-Size" to "100",
                        "type" to if (title.series) "2" else "1"))
                    val container = response.optJSONObject("MediaContainer") ?: continue
                    if (PlexJson.belongs(container, library.id)) {
                        candidates += container.rows("Metadata").filter { PlexJson.belongs(it, library.id) }
                    }
                }
                val item = StreamCatalog.match(title, candidates) ?: continue
                val key = item.optString("ratingKey")
                val target = if (episode == null) LibraryItem(key, title.name, "movie") else {
                    val leaves = serverRequest("/library/metadata/$key/allLeaves").optJSONObject("MediaContainer") ?: continue
                    if (!PlexJson.belongs(leaves, library.id)) continue
                    val row = leaves.rows("Metadata", 5000).singleOrNull {
                        it.optString("type") == "episode" && PlexJson.belongs(it, library.id) &&
                            it.optString("grandparentRatingKey", key) == key && it.optInt("parentIndex") == episode.season &&
                            it.optInt("index") == episode.number && PlexJson.numericId.matches(it.optString("ratingKey"))
                    } ?: continue
                    LibraryItem(row.getString("ratingKey"), row.optString("title"), "episode")
                }
                val track = playable(target, library).first()
                if (selectedServer !== linked) return emptyList()
                result += StreamSource("Plex · ${linked.name} · ${library.title}", track, plex = true)
            } catch (_: IOException) {
                // A missing library on this server must not hide the other matches.
            }
        }
        return result
    }

    internal suspend fun watching(library: PlexLibrary): List<LibraryItem> {
        requireLibrary(library)
        val type = if (library.type == "movie") "movie" else "episode"
        val root = serverRequest("/library/sections/${library.id}/all", mapOf(
            "type" to if (type == "movie") "1" else "4", "inProgress" to "1", "sort" to "lastViewedAt:desc",
            "X-Plex-Container-Size" to "60"))
        return authenticatedImages(PlexJson.page(root, library.id, type, 0)).items.filter { it.resumeMs > 0 }
    }

    private val progressLock = kotlinx.coroutines.sync.Mutex()
    internal val changed = kotlinx.coroutines.flow.MutableStateFlow(0L)
    private val reports = kotlinx.coroutines.CoroutineScope(kotlinx.coroutines.SupervisorJob() + kotlinx.coroutines.Dispatchers.Main.immediate)

    internal suspend fun dismiss(item: LibraryItem) {
        require(PlexJson.numericId.matches(item.id))
        val server = selectedServer ?: return
        val command = WatchCommand.dismiss(item.id)
        progressLock.withLock {
            if (server === selectedServer) send(server, command)
        }
    }

    private suspend fun send(server: PlexServer, command: WatchCommand) {
        request(selectedBase + command.path + "?" + query(command.values), method = command.method,
            token = server.token, timeoutMs = 5000, parseJson = false)
        if (selectedServer === server && command.values["state"] != "playing") changed.value++
    }

    private fun progress(id: String, duration: Long): (String, Long) -> Unit {
        val server = checkNotNull(selectedServer)
        return { state, time ->
            reports.launch {
                progressLock.withLock {
                    if (server === selectedServer && hasAccount) {
                        try { send(server, WatchCommand.report(id, duration, state, time)) }
                        catch (_: IOException) { /* Continue playback on a temporary server outage. */ }
                    }
                }
            }
        }
    }

    suspend fun playable(item: LibraryItem, target: PlexLibrary? = selectedLibrary): List<PlayableTrack> {
        require(PlexJson.numericId.matches(item.id))
        val library = target ?: throw IOException("Choose a Plex library first.")
        require(library in availableLibraries)
        val video = item.type == "movie" || item.type == "episode"
        val collection = item.type == "album" || item.type == "playlist"
        require(video || collection || item.type == "track") { "Select a track, album, playlist, movie, or episode." }
        val path = when (item.type) {
            "playlist" -> "/playlists/${item.id}/items"
            "album" -> "/library/metadata/${item.id}/children"
            else -> "/library/metadata/${item.id}"
        }
        val result = mutableListOf<PlayableTrack>()
        var offset = 0
        do {
            val root = serverRequest(path, mapOf("X-Plex-Container-Start" to offset.toString(), "X-Plex-Container-Size" to "200"))
            val container = root.optJSONObject("MediaContainer") ?: throw IOException("Plex returned invalid media metadata.")
            if (item.type != "playlist" && !PlexJson.belongs(container, library.id)) throw IOException("Different library.")
            val rows = container.optJSONArray("Metadata") ?: JSONArray()
            val ordered = (0 until rows.length()).mapNotNull { rows.optJSONObject(it) }
                .let { if (item.type == "album") it.sortedWith(compareBy({ row -> row.optInt("parentIndex") }, { row -> row.optInt("index") })) else it }
            for (row in ordered) {
                val expected = if (video) item.type else "track"
                if (row.optString("type") != expected || !PlexJson.belongs(row, if (item.type == "playlist") null else library.id)) continue
                if (!collection && row.optString("ratingKey") != item.id) continue
                if (item.type == "album" && row.has("parentRatingKey") && row.optString("parentRatingKey") != item.id) continue
                val track = playableRow(row, video) ?: continue
                result += if (video) track else {
                    val session = preferences.getString("session", null) ?: UUID.randomUUID().toString().also {
                        preferences.edit().putString("session", it).apply()
                    }
                    track.copy(listeningKey = "listen.${selectedServer!!.id}.${library.id}", session = session,
                        collectionId = item.id, collectionType = item.type)
                }
            }
            offset += rows.length()
            val more = collection && rows.length() > 0 && offset < container.optInt("totalSize", if (rows.length() >= 200) offset + 1 else offset)
            if (!more) break
            if (offset >= 10_000) throw IOException("This collection exceeds the 10,000-track playback limit.")
        } while (true)
        if (result.isEmpty()) throw IOException("Plex did not return a playable original file for this selection.")
        return result
    }

    private fun playableRow(row: JSONObject, video: Boolean): PlayableTrack? {
        val id = row.optString("ratingKey")
        if (!PlexJson.numericId.matches(id)) return null
        val media = row.optJSONArray("Media") ?: return null
        for (mediaIndex in 0 until minOf(16, media.length())) {
            val version = media.optJSONObject(mediaIndex) ?: continue
            val parts = version.optJSONArray("Part") ?: continue
            if (parts.length() != 1) continue
            val part = parts.optJSONObject(0) ?: continue
            val path = part.optString("key")
            if (!PlexJson.safePart(path)) continue
            val title = row.optString("title").take(400)
            val compatibility = transcode(id, mediaIndex, video)
            return PlayableTrack(id, title, row.optString("grandparentTitle"), row.optString("parentTitle"),
                selectedBase + path, imageUrl(row.optString("parentThumb", row.optString("thumb"))), row.optLong("duration"),
                video, PlexJson.mime(version.optString("container"), video), headers(), compatibility,
                resumeMs = if (video) resumeOffset(row.optLong("viewOffset"), row.optLong("duration")) else 0,
                report = if (video) progress(id, row.optLong("duration")) else null,
                allowDownload = video && selectedServer?.allowSync == true,
                queueItemId = row.optString("playlistItemID").takeIf(PlexJson.numericId::matches).orEmpty())
        }
        return null
    }

    private fun transcode(id: String, mediaIndex: Int, video: Boolean): String {
        val filters = linkedMapOf(
        "path" to "/library/metadata/$id", "mediaIndex" to mediaIndex.toString(), "partIndex" to "0", "protocol" to "hls",
        "directPlay" to "0", "directStream" to "0", "session" to UUID.randomUUID().toString(),
        "X-Plex-Client-Profile-Name" to "Android",
        "X-Plex-Client-Identifier" to clientIdentifier, "X-Plex-Token" to selectedServer!!.token,
        )
        if (video) {
            filters.putAll(mapOf("subtitles" to "none", "videoQuality" to "100", "videoResolution" to "1920x1080", "maxVideoBitrate" to "20000",
                "X-Plex-Client-Profile-Extra" to "add-transcode-target(type=videoProfile&context=streaming&protocol=hls&container=mpegts&videoCodec=h264&audioCodec=aac&replace=true)"))
        } else {
            filters.putAll(mapOf("audioCodec" to "aac", "audioBitrate" to "320",
                "X-Plex-Client-Profile-Extra" to "add-transcode-target(type=musicProfile&context=streaming&protocol=hls&container=mpegts&audioCodec=aac&replace=true)"))
        }
        return selectedBase + (if (video) "/video" else "/music") + "/:/transcode/universal/start.m3u8?" + query(filters)
    }

    /** Authenticated image URLs are consumed only by the native image loader. */
    fun imageUrl(path: String): String {
        if (path.isEmpty() || selectedBase.isEmpty() || !PlexJson.safeImage(path)) return ""
        val token = selectedServer?.token ?: return ""
        return selectedBase + path + "?" + query(mapOf("X-Plex-Token" to token))
    }

    private fun authenticatedImages(page: BrowsePage): BrowsePage = page.copy(
        items = page.items.map { it.copy(thumb = imageUrl(it.thumb)) },
    )

    fun disconnect() {
        selectionGeneration.incrementAndGet()
        linkGeneration.incrementAndGet()
        activePinId = 0
        credentials.clearAccountToken()
        account = ""
        availableServers = emptyMap()
        availableLibraries = emptyList()
        selectedServer = null
        selectedLibrary = null
        selectedBase = ""
        preferences.edit().clear().apply()
    }

    private fun requireLibrary(library: PlexLibrary) {
        require(availableLibraries.any { it.id == library.id && it.type == library.type }) { "Choose a library from the selected server." }
        if (selectedLibrary?.id != library.id) setSelectedLibrary(library)
    }

    private suspend fun serverRequest(path: String, filters: Map<String, String> = emptyMap()): JSONObject {
        val server = selectedServer ?: throw IOException("Choose a Plex server first.")
        val base = selectedBase
        val generation = selectionGeneration.get()
        if (base.isEmpty()) throw IOException("Choose a Plex server first.")
        val result = request(base + path + if (filters.isEmpty()) "" else "?" + query(filters), token = server.token) as? JSONObject
            ?: throw IOException("Plex returned an invalid response.")
        if (generation != selectionGeneration.get() || selectedServer?.id != server.id || selectedBase != base) {
            throw CancellationException("The Plex library selection changed.")
        }
        return result
    }

    private fun headers(): Map<String, String> = mapOf(
        "X-Plex-Product" to "iPlex", "X-Plex-Platform" to "Android", "X-Plex-Device" to "Android",
        "X-Plex-Client-Identifier" to clientIdentifier, "X-Plex-Token" to selectedServer!!.token,
    )

    private suspend fun request(url: String, method: String = "GET", token: String = "", limit: Int = 8 * 1024 * 1024, timeoutMs: Int = 18000, parseJson: Boolean = true): Any =
        suspendCancellableCoroutine { continuation ->
            val active = AtomicReference<HttpURLConnection?>()
            val future = network.submit {
                try {
                    if (!continuation.isActive) return@submit
                    val connection = URI(url).toURL().openConnection() as HttpURLConnection
                    active.set(connection)
                    if (!continuation.isActive) { connection.disconnect(); return@submit }
                    connection.instanceFollowRedirects = false
                    connection.connectTimeout = timeoutMs
                    connection.readTimeout = timeoutMs
                    connection.requestMethod = method
                    connection.setRequestProperty("Accept", "application/json")
                    connection.setRequestProperty("X-Plex-Product", "iPlex")
                    connection.setRequestProperty("X-Plex-Version", BuildConfig.VERSION_NAME)
                    connection.setRequestProperty("X-Plex-Client-Identifier", clientIdentifier)
                    connection.setRequestProperty("X-Plex-Platform", "Android")
                    connection.setRequestProperty("X-Plex-Device", "Android")
                    connection.setRequestProperty("X-Plex-Device-Name", "iPlex")
                    connection.setRequestProperty("Cache-Control", "no-store")
                    if (token.isNotEmpty()) connection.setRequestProperty("X-Plex-Token", token)
                    if (method == "POST") { connection.doOutput = true; connection.setFixedLengthStreamingMode(0); connection.outputStream.close() }
                    val status = connection.responseCode
                    if (status !in 200..299) throw PlexHttpException(status)
                    if (!parseJson) {
                        if (continuation.isActive) continuation.resume(Unit)
                        return@submit
                    }
                    if (connection.contentLengthLong > limit) throw IOException("The Plex response was too large.")
                    val bytes = ByteArrayOutputStream()
                    connection.inputStream.use { input ->
                        val buffer = ByteArray(16384)
                        while (true) {
                            if (!continuation.isActive) throw CancellationException()
                            val count = input.read(buffer)
                            if (count < 0) break
                            if (bytes.size() + count > limit) throw IOException("The Plex response was too large.")
                            bytes.write(buffer, 0, count)
                        }
                    }
                    val value = try { JSONTokener(bytes.toString("UTF-8")).nextValue() }
                        catch (_: org.json.JSONException) { throw IOException("Plex returned an invalid JSON response.") }
                    if (continuation.isActive) continuation.resume(value)
                } catch (error: Exception) {
                    if (continuation.isActive) continuation.resumeWithException(error)
                } finally { active.getAndSet(null)?.disconnect() }
            }
            continuation.invokeOnCancellation { active.getAndSet(null)?.disconnect(); future.cancel(true) }
        }

    companion object {
        private const val PAGE_SIZE = 60
        private val network = Executors.newFixedThreadPool(4) { task -> Thread(task, "iplex-plex").apply { isDaemon = true } }
        internal fun query(values: Map<String, String>): String = values.entries.joinToString("&") {
            URLEncoder.encode(it.key, "UTF-8") + "=" + URLEncoder.encode(it.value, "UTF-8")
        }
    }
}

private class PlexHttpException(val status: Int) : IOException("Plex returned HTTP $status.")

/** Bounded parsers and URL policies shared with local unit tests. */
internal object PlexJson {
    val numericId = Regex("[1-9][0-9]{0,19}")
    val shortCode = Regex("[A-Za-z0-9]{4}")
    fun validToken(value: String): Boolean = value.length in 1..4096 && value.all { it.isLetterOrDigit() && it.code < 128 || it in "-._~" }

    fun pin(root: JSONObject): PlexPin {
        val id = root.optLong("id")
        val code = root.optString("code")
        val expires = root.optInt("expiresIn", 300)
        if (id <= 0 || !shortCode.matches(code) || expires <= 0) throw IOException("Plex returned an invalid or expired link code.")
        return PlexPin(id, code, expires.coerceAtMost(900))
    }

    fun safeBase(value: String): Boolean = runCatching {
        val url = URI(value)
        val host = url.host?.lowercase().orEmpty()
        url.scheme == "https" && (host == "plex.direct" || host.endsWith(".plex.direct")) &&
            url.rawUserInfo == null && url.rawQuery == null && url.rawFragment == null && url.path in listOf("", "/") &&
            (url.port == -1 || url.port in 1..65535) && value.length <= 2048
    }.getOrDefault(false)

    fun safePart(path: String): Boolean = runCatching {
        val uri = URI(path)
        val decoded = uri.path
        path.length <= 2048 && Regex("/library/parts/[0-9]{1,20}/.+").matches(path) && uri.scheme == null &&
            uri.rawQuery == null && uri.rawFragment == null && '\\' !in decoded && '%' !in decoded &&
            "//" !in decoded && decoded.split('/').none { it == "." || it == ".." }
    }.getOrDefault(false)

    fun safeImage(path: String): Boolean = Regex("(?:/library/metadata/[0-9]+/(?:thumb|art)|/playlists/[0-9]+/composite)(?:/[0-9]+)?").matches(path)

    fun servers(rows: JSONArray): List<PlexServer> {
        if (rows.length() > 100) throw IOException("Plex returned too many servers.")
        return (0 until rows.length()).mapNotNull server@ { index ->
            val row = rows.optJSONObject(index) ?: return@server null
            val id = row.optString("clientIdentifier")
            val token = row.optString("accessToken")
            if (!row.optString("provides").split(',').map(String::trim).contains("server") ||
                !Regex("[A-Za-z0-9._-]{1,200}").matches(id) || !validToken(token)) return@server null
            val connections = row.optJSONArray("connections") ?: JSONArray()
            val safe = (0 until minOf(32, connections.length())).mapNotNull connection@ { n ->
                val entry = connections.optJSONObject(n) ?: return@connection null
                val uri = entry.optString("uri")
                if (!safeBase(uri)) null else PlexConnection(uri, entry.optBoolean("local"), entry.optBoolean("relay"))
            }.distinctBy { it.uri }.sortedBy { if (it.relay) 2 else if (it.local) 0 else 1 }
            if (safe.isEmpty()) null else PlexServer(id, row.optString("name").take(300), token, safe, row.optBoolean("allowSync", false))
        }.distinctBy { it.id }.sortedBy { it.name.lowercase() }
    }

    fun libraries(root: JSONObject): List<PlexLibrary> {
        val container = root.optJSONObject("MediaContainer") ?: throw IOException("Plex returned an invalid library list.")
        val rows = container.optJSONArray("Directory") ?: if (container.optInt("size", -1) == 0) JSONArray()
            else throw IOException("Plex returned an invalid library list.")
        if (rows.length() > 2000) throw IOException("Plex returned too many libraries.")
        return (0 until rows.length()).mapNotNull { index ->
            val row = rows.optJSONObject(index) ?: return@mapNotNull null
            val id = row.optString("key")
            val type = row.optString("type")
            if (!numericId.matches(id) || type !in listOf("artist", "movie", "show")) null
            else PlexLibrary(id, row.optString("title").take(300), type)
        }.distinctBy { it.id }.sortedBy { it.title.lowercase() }
    }

    fun belongs(row: JSONObject, section: String?): Boolean = section == null || !row.has("librarySectionID") || row.optString("librarySectionID") == section

    fun page(root: JSONObject, section: String?, expected: String, start: Int): BrowsePage {
        val container = root.optJSONObject("MediaContainer") ?: throw IOException("Plex returned an invalid library page.")
        if (!belongs(container, section)) throw IOException("Plex returned a different library.")
        val rows = container.optJSONArray(if (expected == "genre") "Directory" else "Metadata") ?: JSONArray()
        if (rows.length() > 2000) throw IOException("Plex returned too many library items.")
        val items = (0 until rows.length()).mapNotNull { index ->
            val row = rows.optJSONObject(index) ?: return@mapNotNull null
            var id = row.optString(if (expected == "genre") "key" else "ratingKey")
            if (expected == "genre" && !numericId.matches(id)) {
                id = runCatching { URI(id).rawQuery?.split('&')?.firstOrNull { it.startsWith("genre=") }?.substringAfter('=') }.getOrNull().orEmpty()
            }
            val type = if (expected == "genre") "genre" else row.optString("type")
            val title = row.optString("title")
            if (!numericId.matches(id) || type != expected || title.isBlank() || title.length > 400 || !belongs(row, section) ||
                type == "playlist" && row.optString("playlistType") != "audio") return@mapNotNull null
            LibraryItem(if (type == "genre") "genre:$id" else id, title, type,
                row.optString("grandparentTitle", row.optString("parentTitle", row.optString("year"))),
                row.optString("thumb", row.optString("parentThumb", row.optString("composite"))).takeIf(::safeImage).orEmpty(),
                row.optLong("duration").coerceAtLeast(0), row.optInt("parentIndex"), row.optInt("index"),
                row.optString("summary").take(8000), row.optString("key").take(2048),
                resumeOffset(row.optLong("viewOffset"), row.optLong("duration")),
                row.optString("playlistItemID").takeIf(numericId::matches).orEmpty())
        }.let { if (expected == "track") it else it.distinctBy(LibraryItem::id) }
        val end = start.toLong() + rows.length()
        val total = maxOf(end, container.optLong("totalSize", if (rows.length() >= 60) end + 1 else end))
            .coerceAtMost(Int.MAX_VALUE.toLong()).toInt()
        return BrowsePage(items, total, start, rows.length())
    }

    fun mime(container: String, video: Boolean): String = when (container.lowercase()) {
        "mkv", "matroska" -> "video/x-matroska"
        "webm" -> if (video) "video/webm" else "audio/webm"
        "mp4", "m4v" -> if (video) "video/mp4" else "audio/mp4"
        "m4a" -> "audio/mp4"
        "aac" -> "audio/aac"
        "mp3" -> "audio/mpeg"
        "flac" -> "audio/flac"
        "wav" -> "audio/wav"
        "ogg", "opus" -> "audio/ogg"
        else -> ""
    }
}
