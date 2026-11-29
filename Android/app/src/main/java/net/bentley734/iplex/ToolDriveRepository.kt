package net.bentley734.iplex

import android.content.Context
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.currentCoroutineContext
import kotlinx.coroutines.ensureActive
import kotlinx.coroutines.suspendCancellableCoroutine
import kotlinx.coroutines.withContext
import org.json.JSONArray
import org.json.JSONObject
import java.io.ByteArrayOutputStream
import java.io.IOException
import java.net.HttpURLConnection
import java.net.URI
import java.text.Normalizer
import java.time.LocalDate
import java.util.Locale
import java.util.concurrent.Executors
import java.util.concurrent.atomic.AtomicReference
import kotlin.coroutines.resume
import kotlin.coroutines.resumeWithException

data class ArchiveSource(
    val id: Long,
    val version: String,
    val taper: String = "",
    val gear: String = "",
    val length: String = "",
    val rating: Double? = null,
    val recordingType: String = "",
    val lineage: String = "",
    val codec: String = "",
    val lossless: String = "",
) {
    val versionNumber: Int get() = Regex("V\\.([0-9]{1,3})").matchEntire(version)?.groupValues?.get(1)?.toIntOrNull() ?: -1
    val label: String get() = listOf(version, taper, recordingType, length).filter(String::isNotBlank).joinToString(" · ")
}

data class ArchiveShow(
    val id: Long,
    val date: String,
    val venue: String,
    val city: String,
    val state: String,
    val country: String,
    val sources: List<ArchiveSource>,
    val songs: List<String> = emptyList(),
    val festival: String = "",
    val tour: String = "",
) {
    val location: String get() = listOf(city, state, country).filter(String::isNotBlank).joinToString(", ")
    val year: Int get() = date.take(4).toIntOrNull() ?: 0
    val searchText: String by lazy {
        val original = (listOf(date, venue, location, festival, tour) + songs + sources.map(ArchiveSource::label))
            .joinToString(" ").lowercase(Locale.ROOT)
        original + " " + Normalizer.normalize(original, Normalizer.Form.NFD)
            .replace(Regex("\\p{M}+"), "").replace("æ", "ae").replace("œ", "oe")
    }
}

/** The bundled catalog selects recordings; live replies can only name their exact MP3 paths. */
class ToolDriveRepository(context: Context) {
    private val assets = context.applicationContext.assets
    @Volatile private var catalog: List<ArchiveShow>? = null

    suspend fun shows(): List<ArchiveShow> {
        catalog?.let { return it }
        return withContext(Dispatchers.IO) {
            val bytes = assets.open("catalog.json").use { input ->
                val output = ByteArrayOutputStream()
                val buffer = ByteArray(16384)
                while (true) {
                    currentCoroutineContext().ensureActive()
                    val count = input.read(buffer)
                    if (count < 0) break
                    if (output.size() + count > 8 * 1024 * 1024) throw IOException("The bundled concert catalog is too large.")
                    output.write(buffer, 0, count)
                }
                output.toByteArray()
            }
            val parsed = ToolDriveJson.catalog(JSONObject(String(bytes, Charsets.UTF_8)))
            currentCoroutineContext().ensureActive()
            catalog = parsed
            parsed
        }
    }

    suspend fun tracks(show: ArchiveShow, source: ArchiveSource): List<PlayableTrack> {
        val trustedShow = shows().firstOrNull { it.id == show.id && it.date == show.date }
            ?: throw IOException("Choose a concert from the Tool Drive catalog.")
        val trustedSource = trustedShow.sources.firstOrNull { it.id == source.id }
            ?: throw IOException("Choose a recording from this concert.")
        val url = ToolDriveJson.resolveUrl(trustedShow.date, trustedSource.versionNumber)
        val payload = fetch(url)
        currentCoroutineContext().ensureActive()
        return ToolDriveJson.tracks(payload, trustedShow, trustedSource)
    }

    private suspend fun fetch(url: String): JSONObject = suspendCancellableCoroutine { continuation ->
        val active = AtomicReference<HttpURLConnection?>()
        val future = network.submit {
            try {
                if (!continuation.isActive) return@submit
                val connection = URI(url).toURL().openConnection() as HttpURLConnection
                active.set(connection)
                if (!continuation.isActive) { connection.disconnect(); return@submit }
                connection.instanceFollowRedirects = false
                connection.connectTimeout = 15000
                connection.readTimeout = 30000
                connection.setRequestProperty("Accept", "application/json")
                connection.setRequestProperty("User-Agent", "iPlex Android/${BuildConfig.VERSION_NAME}")
                val status = connection.responseCode
                if (status !in 200..299) throw IOException("The Tool Drive stream service returned HTTP $status.")
                if (connection.contentLengthLong > MAX_RESPONSE) throw IOException("The concert track list is too large.")
                val output = ByteArrayOutputStream()
                connection.inputStream.use { input ->
                    val buffer = ByteArray(16384)
                    while (true) {
                        if (!continuation.isActive) throw CancellationException()
                        val count = input.read(buffer)
                        if (count < 0) break
                        if (output.size() + count > MAX_RESPONSE) throw IOException("The concert track list is too large.")
                        output.write(buffer, 0, count)
                    }
                }
                val root = try { JSONObject(output.toString("UTF-8")) }
                    catch (_: org.json.JSONException) { throw IOException("Tool Drive returned an invalid track-list response.") }
                if (continuation.isActive) continuation.resume(root)
            } catch (error: Exception) {
                if (continuation.isActive) continuation.resumeWithException(error)
            } finally { active.getAndSet(null)?.disconnect() }
        }
        continuation.invokeOnCancellation { active.getAndSet(null)?.disconnect(); future.cancel(true) }
    }

    companion object {
        private const val MAX_RESPONSE = 1024 * 1024
        private val network = Executors.newFixedThreadPool(2) { task -> Thread(task, "iplex-tooldrive").apply { isDaemon = true } }
    }
}

internal object ToolDriveJson {
    private const val ORIGIN = "https://tooldriveproject.net"

    fun validDate(date: String): Boolean = Regex("[0-9]{4}-[0-9]{2}-[0-9]{2}").matches(date) &&
        runCatching { LocalDate.parse(date).let { it.year in 1..9999 && it.toString() == date } }.getOrDefault(false)

    fun resolveUrl(date: String, version: Int): String {
        if (!validDate(date) || version !in 0..999) throw IOException("This recording has an invalid date or version.")
        return "$ORIGIN/api/stream/resolve.php?date=$date&ver=$version"
    }

    fun catalog(root: JSONObject): List<ArchiveShow> {
        val rows = root.optJSONArray("shows") ?: throw IOException("The concert catalog is missing.")
        if (rows.length() !in 1..10_000) throw IOException("The concert catalog is empty or too large.")
        val ids = hashSetOf<Long>()
        val sourceIds = hashSetOf<Long>()
        return (0 until rows.length()).map { index ->
            val row = rows.optJSONObject(index) ?: throw IOException("The concert catalog contains an invalid show.")
            val id = row.optLong("id")
            val date = row.optString("date")
            if (id <= 0 || !ids.add(id) || !validDate(date)) throw IOException("The concert catalog contains an invalid or duplicate show.")
            val sources = row.optJSONArray("sources") ?: JSONArray()
            if (sources.length() !in 1..250) throw IOException("A concert has no usable recordings.")
            val recordings = (0 until sources.length()).map { n ->
                val source = sources.optJSONObject(n) ?: throw IOException("The catalog contains an invalid recording.")
                val sourceId = source.optLong("id")
                if (sourceId <= 0 || !sourceIds.add(sourceId) || source.optString("status") != "OTD") {
                    throw IOException("The catalog contains an invalid, duplicate, or unavailable recording.")
                }
                val rating = source.optDouble("rating", Double.NaN).takeIf { it.isFinite() && it in 0.0..10.0 }
                ArchiveSource(sourceId, field(source, "version", 20), field(source, "taper"), field(source, "gear"),
                    field(source, "length", 100), rating, field(source, "recordingType"), field(source, "lineage", 8000),
                    field(source, "codec", 100), field(source, "lossless", 100)).also {
                    if (it.versionNumber !in 0..999) throw IOException("The catalog contains an invalid recording version.")
                }
            }
            val songs = row.optJSONArray("songs") ?: JSONArray()
            if (songs.length() > 250) throw IOException("A concert set list is too large.")
            ArchiveShow(id, date, field(row, "venue"), field(row, "city"), field(row, "state"), field(row, "country"),
                recordings, (0 until songs.length()).map { songs.optString(it).take(300) }, field(row, "festival"), field(row, "tour"))
        }.sortedByDescending(ArchiveShow::date)
    }

    fun tracks(root: JSONObject, show: ArchiveShow, source: ArchiveSource): List<PlayableTrack> {
        val version = source.versionNumber
        resolveUrl(show.date, version)
        val rows = root.optJSONObject("data")?.optJSONArray("tracks")
        if (root.opt("ok") != true || rows == null || rows.length() !in 1..250) {
            throw IOException("This recording has no available live track list.")
        }
        val date = Regex.escape(show.date)
        val year = show.date.take(4)
        val pattern = Regex("/mp3_2\\.0/$year/tool$date\\.v$version/tool$date\\.v$version\\.t([0-9]{1,3})\\.mp3")
        val numbers = hashSetOf<Int>()
        return (0 until rows.length()).map { index ->
            val row = rows.optJSONObject(index) ?: throw IOException("The concert track list is invalid.")
            val numberValue = row.opt("trackNumber")
            val number = if (numberValue is Number && numberValue.toDouble() == numberValue.toInt().toDouble()) numberValue.toInt() else -1
            val path = row.optString("url")
            val match = if (path.length <= 2048) pattern.matchEntire(path) else null
            if (number !in 1..999 || !numbers.add(number) || match?.groupValues?.get(1)?.toIntOrNull() != number) {
                throw IOException("The concert track list contains an unsafe or mismatched audio path.")
            }
            val title = field(row, "title", 300).trim().ifEmpty { "Track $number" }
            val duration = row.optDouble("durationSeconds", Double.NaN).takeIf { it.isFinite() && it in 0.0..28_800.0 }
            PlayableTrack("tooldrive:${show.id}:${source.id}:$number", title, artist = "TOOL",
                album = listOf(show.date, show.venue).filter(String::isNotBlank).joinToString(" · "),
                url = ORIGIN + path, durationMs = duration?.times(1000)?.toLong() ?: 0, mimeType = "audio/mpeg")
        }
    }

    private fun field(root: JSONObject, name: String, maximum: Int = 400): String {
        val value = root.optString(name).takeUnless { it == "null" }.orEmpty()
        if (value.length > maximum) throw IOException("The concert data contains an oversized text field.")
        return value
    }
}
