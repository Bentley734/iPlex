package net.bentley734.iplex

import android.content.Context
import androidx.compose.runtime.getValue
import androidx.compose.runtime.mutableStateOf
import androidx.compose.runtime.setValue
import java.io.File
import java.util.UUID
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.Job
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.launch
import kotlinx.coroutines.withContext
import okhttp3.Request
import org.json.JSONArray
import org.json.JSONObject

internal data class OfflineVideo(val id: String, val title: String) {
    fun track() = PlayableTrack("offline:$id", title, url = "", video = true, offlineId = id)
}

internal object VideoFiles {
    private val idPattern = Regex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")
    fun file(context: Context, id: String): File {
        require(idPattern.matches(id))
        return File(context.filesDir, "video-$id")
    }

    fun canSave(track: PlayableTrack) = track.video && track.allowDownload &&
        track.url.substringBefore('?').substringAfterLast('.').lowercase() in setOf("mp4", "m4v", "mov", "webm", "mkv")

    fun hasVideoHeader(data: ByteArray) = data.size >= 12 &&
        (String(data, 4, 4, Charsets.US_ASCII) == "ftyp" ||
            data.take(4).map { it.toInt() and 255 } == listOf(0x1a, 0x45, 0xdf, 0xa3))

    suspend fun save(context: Context, track: PlayableTrack, id: String) = withContext(Dispatchers.IO) {
        require(canSave(track))
        val output = file(context, id)
        val request = prepareMediaRequest(track)
        val builder = Request.Builder().url(request.url)
        request.headers.forEach { (name, value) -> builder.header(name, value) }
        val temporary = File.createTempFile("download", ".part", context.cacheDir)
        try {
            mediaHttpClient(request).newCall(builder.build()).execute().use { response ->
                check(response.code == 200)
                val body = checkNotNull(response.body)
                val limit = minOf(2_147_483_647L, temporary.usableSpace - 64 * 1024 * 1024)
                check(body.contentLength() <= limit)
                val header = response.peekBody(12).bytes()
                check(hasVideoHeader(header))
                var size = 0L
                temporary.outputStream().use { sink ->
                    val input = body.byteStream()
                    val buffer = ByteArray(65536)
                    while (true) {
                        currentCoroutineContext().ensureActive()
                        val count = input.read(buffer)
                        if (count == -1) break
                        size += count
                        check(size <= limit)
                        sink.write(buffer, 0, count)
                    }
                }
                check(size > 12 && (body.contentLength() < 0 || size == body.contentLength()))
            }
            currentCoroutineContext().ensureActive()
            check(temporary.renameTo(output))
        } finally { temporary.delete() }
    }
}

internal class StreamModel(
    private val context: Context,
    private val repository: PlexRepository,
    private val scope: CoroutineScope,
) {
    private val saved = context.getSharedPreferences("istream", Context.MODE_PRIVATE)
    private var browseJob: Job? = null
    private var detailsJob: Job? = null
    private var sourceJob: Job? = null
    private var downloadJob: Job? = null
    var category by mutableStateOf("Movies")
    var query by mutableStateOf("")
    var titles by mutableStateOf(emptyList<StreamTitle>())
    var loading by mutableStateOf(false)
    var issue by mutableStateOf("")
    var selected by mutableStateOf<StreamTitle?>(null)
    var episodes by mutableStateOf(emptyList<StreamEpisode>())
    var episode by mutableStateOf<StreamEpisode?>(null)
    var sources by mutableStateOf(emptyList<StreamSource>())
    var looking by mutableStateOf(false)
    var sourceIssue by mutableStateOf("")
    var addon by mutableStateOf("")
    var watchlist by mutableStateOf(read("watchlist").map(StreamTitle::restore))
    var downloads by mutableStateOf(read("videos").map {
        OfflineVideo(it.getString("id"), it.getString("name"))
    }.filter { VideoFiles.file(context, it.id).isFile })
    var downloading by mutableStateOf("")
    var downloadIssue by mutableStateOf("")

    private fun read(key: String) = runCatching {
        val array = JSONArray(saved.getString(key, "[]") ?: "[]")
        (0 until array.length()).mapNotNull(array::optJSONObject)
    }.getOrDefault(emptyList())

    fun browse(tab: String, search: String = "") {
        browseJob?.cancel()
        category = tab
        query = search
        titles = emptyList()
        issue = ""
        loading = tab != "Watchlist"
        if (!loading) return
        browseJob = scope.launch {
            try { titles = StreamCatalog.browse(tab, query) }
            catch (e: CancellationException) { throw e }
            catch (_: Exception) { issue = "Couldn’t load the catalog. Try again or open your watchlist." }
            loading = false
        }
    }

    fun toggle(title: StreamTitle) {
        watchlist = if (watchlist.any { it.key == title.key }) watchlist.filterNot { it.key == title.key }
            else listOf(title) + watchlist
        saved.edit().putString("watchlist", JSONArray(watchlist.map { it.saved() }).toString()).apply()
    }

    fun close() {
        detailsJob?.cancel()
        sourceJob?.cancel()
        selected = null
        episode = null
        episodes = emptyList()
        sources = emptyList()
        looking = false
        sourceIssue = ""
    }

    fun open(title: StreamTitle) {
        close()
        selected = title
        if (!title.series) { lookup(title, null); return }
        looking = true
        detailsJob = scope.launch {
            try {
                episodes = StreamCatalog.episodes(title)
                if (episodes.isEmpty()) { looking = false; sourceIssue = "No released episodes found." }
                else lookup(title, episodes.first())
            } catch (e: CancellationException) { throw e }
            catch (_: Exception) { looking = false; sourceIssue = "Episodes are unavailable. Try again later." }
        }
    }

    fun lookup(title: StreamTitle, chosen: StreamEpisode?) {
        sourceJob?.cancel()
        episode = chosen
        sources = emptyList()
        looking = true
        sourceIssue = ""
        sourceJob = scope.launch {
            val plex = try { repository.linkedSources(title, chosen) }
                catch (e: CancellationException) { throw e } catch (_: Exception) { emptyList() }
            sources = plex
            val extra = if (addon.isBlank()) emptyList() else try { StreamCatalog.addon(addon, title, chosen) }
                catch (e: CancellationException) { throw e } catch (_: Exception) { emptyList() }
            sources = StreamCatalog.ordered(plex, extra)
            looking = false
            if (sources.isEmpty()) sourceIssue = "No playable match on this Plex server or configured add-on."
        }
    }

    fun save(track: PlayableTrack) {
        if (downloading.isNotEmpty()) return
        downloading = track.title
        downloadIssue = ""
        downloadJob = scope.launch {
            val entry = OfflineVideo(UUID.randomUUID().toString(), track.title)
            try {
                VideoFiles.save(context, track, entry.id)
                downloads = listOf(entry) + downloads
                writeDownloads()
            } catch (e: CancellationException) { VideoFiles.file(context, entry.id).delete(); throw e }
            catch (_: Exception) { downloadIssue = "Couldn’t save this video. Check its format and available storage." }
            finally { downloading = "" }
        }
    }

    fun cancelDownload() { downloadJob?.cancel() }

    fun delete(video: OfflineVideo) {
        val file = VideoFiles.file(context, video.id)
        if (file.isFile && !file.delete()) { downloadIssue = "Couldn’t remove this download."; return }
        downloads = downloads - video
        writeDownloads()
    }

    private fun writeDownloads() {
        saved.edit().putString("videos", JSONArray(downloads.map {
            JSONObject().put("id", it.id).put("name", it.title)
        }).toString()).apply()
    }
}
