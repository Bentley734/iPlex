package net.bentley734.iplex

import java.text.Normalizer
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.withContext
import okhttp3.HttpUrl.Companion.toHttpUrlOrNull
import okhttp3.MediaType.Companion.toMediaType
import okhttp3.OkHttpClient
import okhttp3.Request
import okhttp3.RequestBody.Companion.toRequestBody
import org.json.JSONObject

internal data class StreamTitle(
    val id: String, val name: String, val series: Boolean, val year: Int,
    val original: String = "", val poster: String = "", val summary: String = "",
    val tmdb: String = "", val episodes: Int = 0,
) {
    val anime get() = id.startsWith("anilist:")
    val type get() = if (series) "series" else "movie"
    val key get() = "$type/$id"
    fun saved(): JSONObject = JSONObject().put("id", id).put("name", name).put("series", series)
        .put("year", year).put("original", original).put("tmdb", tmdb).put("episodes", episodes)
    companion object {
        fun restore(json: JSONObject) = StreamTitle(json.getString("id"), json.getString("name"),
            json.getBoolean("series"), json.getInt("year"), json.optString("original"),
            tmdb = json.optString("tmdb"), episodes = json.optInt("episodes"))
    }
}

internal data class StreamEpisode(val season: Int, val number: Int, val name: String = "") {
    val label get() = "S$season E$number" + if (name.isBlank()) "" else " · $name"
}
internal data class StreamSource(val label: String, val track: PlayableTrack, val plex: Boolean = false)

internal fun JSONObject.rows(key: String, limit: Int = 2000): List<JSONObject> {
    val rows = optJSONArray(key) ?: return emptyList()
    return (0 until minOf(rows.length(), limit)).mapNotNull(rows::optJSONObject)
}

internal object StreamCatalog {
    private const val CINEMA = "https://v3-cinemeta.strem.io"
    private val client = OkHttpClient.Builder().followRedirects(false).followSslRedirects(false).build()

    private suspend fun json(url: String, body: JSONObject? = null): JSONObject = withContext(Dispatchers.IO) {
        val request = Request.Builder().url(url).apply {
            if (body != null) post(body.toString().toRequestBody("application/json".toMediaType()))
        }.build()
        client.newCall(request).execute().use { response ->
            check(response.isSuccessful)
            val bytes = response.peekBody(4_194_305).bytes()
            check(bytes.size <= 4_194_304)
            JSONObject(String(bytes, Charsets.UTF_8))
        }
    }

    suspend fun browse(category: String, query: String): List<StreamTitle> {
        val search = query.trim().take(120)
        if (category == "Anime") {
            val sort = if (search.isEmpty()) "sort:TRENDING_DESC" else "search:${JSONObject.quote(search)},sort:SEARCH_MATCH"
            val graph = "{Page(page:1,perPage:50){media(type:ANIME,isAdult:false,$sort){" +
                "id title{english romaji} format startDate{year} coverImage{large} episodes nextAiringEpisode{episode} description}}}"
            return json("https://graphql.anilist.co", JSONObject().put("query", graph)).getJSONObject("data")
                .getJSONObject("Page").rows("media").mapNotNull(::anime)
        }
        val type = if (category == "Movies") "movie" else "series"
        val suffix = if (search.isBlank()) "" else "/search=" + java.net.URLEncoder.encode(search, "UTF-8").replace("+", "%20")
        return json("$CINEMA/catalog/$type/top$suffix.json").rows("metas", 100)
            .mapNotNull(::cinema).filter { it.type == type }.distinctBy { it.key }
    }

    private fun JSONObject.text(key: String) = if (isNull(key)) "" else optString(key).trim().take(300)
    private fun poster(url: String) = url.takeIf { it.toHttpUrlOrNull()?.isHttps == true }.orEmpty()

    fun cinema(row: JSONObject): StreamTitle? {
        val id = row.text("id")
        val name = row.text("name")
        if (!id.matches(Regex("tt[0-9]{1,14}")) || name.isBlank() || row.text("type") !in listOf("movie", "series")) return null
        return StreamTitle(id, name, row.text("type") == "series",
            row.text("releaseInfo").ifBlank { row.text("year") }.take(4).toIntOrNull() ?: 0,
            row.text("originalTitle").ifBlank { row.text("original_title") }, poster(row.text("poster")),
            row.text("description"), row.text("moviedb_id").ifBlank { row.text("tmdb_id") })
    }

    fun anime(row: JSONObject): StreamTitle? {
        val names = row.optJSONObject("title") ?: return null
        val original = names.text("romaji")
        val name = names.text("english").ifBlank { original }
        val id = row.optLong("id")
        if (id <= 0 || name.isBlank()) return null
        val aired = row.optJSONObject("nextAiringEpisode")?.optInt("episode")?.minus(1) ?: row.optInt("episodes")
        return StreamTitle("anilist:$id", name, row.text("format") != "MOVIE",
            row.optJSONObject("startDate")?.optInt("year") ?: 0, original,
            poster(row.optJSONObject("coverImage")?.text("large").orEmpty()),
            row.text("description").replace(Regex("<[^>]+>"), ""), episodes = aired.coerceIn(0, 5000))
    }

    suspend fun episodes(title: StreamTitle): List<StreamEpisode> {
        if (title.anime) return (1..title.episodes).map { StreamEpisode(1, it) }
        require(title.id.matches(Regex("tt[0-9]+")))
        return json("$CINEMA/meta/series/${title.id}.json").getJSONObject("meta").rows("videos", 5000)
            .map { StreamEpisode(it.optInt("season"), it.optInt("episode"), it.text("title")) }
            .filter { it.season >= 0 && it.number > 0 }.distinctBy { it.season to it.number }
            .sortedWith(compareBy({ it.season == 0 }, { it.season }, { it.number }))
    }

    fun manifestPath(url: String): String {
        val parsed = requireNotNull(url.toHttpUrlOrNull())
        require(parsed.isHttps && parsed.username.isEmpty() && parsed.password.isEmpty() &&
            parsed.fragment == null && parsed.query == null && parsed.encodedPath.endsWith("/manifest.json"))
        return parsed.toString().removeSuffix("/manifest.json")
    }

    suspend fun validateAddon(url: String): String {
        val base = manifestPath(url.trim())
        val doc = json("$base/manifest.json")
        val resources = doc.getJSONArray("resources")
        require((0 until resources.length()).any {
            resources.optString(it) == "stream" || resources.optJSONObject(it)?.optString("name") == "stream"
        })
        return base
    }

    suspend fun addon(base: String, title: StreamTitle, episode: StreamEpisode?): List<StreamSource> {
        val id = title.id + if (episode == null) "" else ":${episode.season}:${episode.number}"
        require(id.matches(Regex("(tt|anilist:)[0-9]+(:[0-9]+:[0-9]+)?")))
        return sources(json("$base/stream/${title.type}/$id.json"), title.name)
    }

    fun sources(json: JSONObject, name: String) = json.rows("streams", 100).mapNotNull { row ->
        val uri = row.optString("url").toHttpUrlOrNull() ?: return@mapNotNull null
        if (!uri.isHttps || uri.username.isNotBlank() || uri.password.isNotBlank() || uri.fragment != null ||
            uri.queryParameterNames.any { it.equals("X-Plex-Token", true) }) return@mapNotNull null
        val label = listOf(row.text("name"), row.text("title")).filter(String::isNotBlank).joinToString(" · ")
        StreamSource(label.ifBlank { uri.host }, PlayableTrack("addon", name, url = uri.toString(), video = true, allowDownload = true))
    }.distinctBy { it.track.url }

    fun ordered(plex: List<StreamSource>, addons: List<StreamSource>) =
        (plex + addons).distinctBy { it.track.url }

    private fun normalized(value: String) = Normalizer.normalize(value, Normalizer.Form.NFKC).lowercase()
        .replace("&", " and ").replace(Regex("[^\\p{L}\\p{N}]+"), " ").trim()

    // An ID conflict always wins over a matching display name. Avoid guessing between remakes.
    fun match(title: StreamTitle, candidates: List<JSONObject>): JSONObject? {
        val names = listOf(title.name, title.original).map(::normalized).filter(String::isNotBlank)
        val rows = candidates.distinctBy { it.optString("ratingKey") }.filter {
            it.text("type") == (if (title.series) "show" else "movie") &&
                it.text("ratingKey").matches(Regex("[1-9][0-9]{0,19}"))
        }
        val approximate = mutableListOf<JSONObject>()
        for (row in rows) {
            val ids = row.rows("Guid").map { it.text("id") } + row.text("guid")
            val imdb = ids.filter { it.startsWith("imdb://") }.map { it.substringAfter("://") }
            val tmdb = ids.filter { it.startsWith("tmdb://") }.map { it.substringAfter("://") }
            if (!title.anime && imdb.isNotEmpty() && imdb.any { it != title.id }) continue
            if (title.tmdb.isNotEmpty() && tmdb.any { it != title.tmdb }) continue
            if (title.id in imdb || title.tmdb.isNotBlank() && title.tmdb in tmdb) return row
            if (title.year > 0 && row.optInt("year") == title.year &&
                listOf(row.text("title"), row.text("originalTitle")).any { normalized(it) in names }) approximate += row
        }
        return approximate.singleOrNull()
    }
}
