package net.bentley734.iplex

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class ToolDriveRepositoryTest {
    private val source = ArchiveSource(3, "V.01", taper = "Recorder")
    private val show = ArchiveShow(1991090501, "1991-09-05", "The Jello Loft", "Los Angeles", "CA", "USA", listOf(source))
    private val path = "/mp3_2.0/1991/tool1991-09-05.v1/tool1991-09-05.v1.t01.mp3"

    private fun reply(url: String = path, number: Number = 1): JSONObject = JSONObject().put("ok", true)
        .put("data", JSONObject().put("tracks", JSONArray().put(JSONObject()
            .put("trackNumber", number).put("url", url).put("title", "Sober").put("durationSeconds", 300.5))))

    @Test fun resolveUsesOnlyFixedHttpsOriginAndCalendarValidDates() {
        assertEquals("https://tooldriveproject.net/api/stream/resolve.php?date=1991-09-05&ver=1", ToolDriveJson.resolveUrl(show.date, 1))
        for (date in listOf("1991-02-29", "2024-02-30", "1991-9-05", "1991-09-05&ver=2", "../bad")) {
            assertThrows(IOException::class.java) { ToolDriveJson.resolveUrl(date, 1) }
        }
        assertTrue(ToolDriveJson.validDate("2024-02-29"))
        assertThrows(IOException::class.java) { ToolDriveJson.resolveUrl(show.date, 1000) }
        assertThrows(IOException::class.java) { ToolDriveJson.resolveUrl(show.date, -1) }
    }

    @Test fun liveTracksMatchDateVersionNumberAndKeepNativePlaybackMetadata() {
        val track = ToolDriveJson.tracks(reply(), show, source).single()
        assertEquals("https://tooldriveproject.net$path", track.url)
        assertEquals("TOOL", track.artist)
        assertEquals("1991-09-05 · The Jello Loft", track.album)
        assertEquals(300_500L, track.durationMs)
        assertEquals("audio/mpeg", track.mimeType)
        assertTrue(track.headers.isEmpty())
    }

    @Test fun rejectsCrossOriginEncodedTraversalWrongShowVersionAndTrack() {
        for (url in listOf(
            "https://evil.example$path", "https://tooldriveproject.net$path", "$path?token=1", "$path#fragment",
            path.replace(".v1", ".v2"), path.replace("1991-09-05", "1991-09-06"), path.replace("t01", "t02"),
            path.replace("/tool1991-09-05.v1/", "/../tool1991-09-05.v1/"), path.replace("t01", "t%30%31"),
        )) assertThrows(url, IOException::class.java) { ToolDriveJson.tracks(reply(url), show, source) }
        assertThrows(IOException::class.java) { ToolDriveJson.tracks(reply(number = 1.5), show, source) }
    }

    @Test fun rejectsDuplicateTrackNumbersEmptyAndOversizedReplies() {
        val duplicate = reply()
        duplicate.getJSONObject("data").getJSONArray("tracks").put(reply().getJSONObject("data").getJSONArray("tracks").get(0))
        assertThrows(IOException::class.java) { ToolDriveJson.tracks(duplicate, show, source) }
        assertThrows(IOException::class.java) { ToolDriveJson.tracks(JSONObject("""{"ok":true,"data":{"tracks":[]}}"""), show, source) }
        val huge = JSONArray()
        repeat(251) { huge.put(JSONObject()) }
        assertThrows(IOException::class.java) { ToolDriveJson.tracks(JSONObject().put("ok", true).put("data", JSONObject().put("tracks", huge)), show, source) }
    }

    @Test fun missingTitlesFallbackAndInvalidDurationsDoNotCreateUnsafeTimes() {
        val payload = reply()
        payload.getJSONObject("data").getJSONArray("tracks").getJSONObject(0).put("title", " ").put("durationSeconds", -1)
        val track = ToolDriveJson.tracks(payload, show, source).single()
        assertEquals("Track 1", track.title)
        assertEquals(0L, track.durationMs)
    }

    @Test fun catalogValidatesAvailabilityAndKeepsSearchableShowMetadata() {
        val root = JSONObject("""{"shows":[{"id":1991090501,"date":"1991-09-05","venue":"The Jello Loft",
            "city":"Los Angeles","state":"CA","country":"USA","songs":["Sober"],"sources":[
            {"id":3,"version":"V.01","status":"OTD","taper":"Recorder","rating":9}]}]}""")
        val concert = ToolDriveJson.catalog(root).single()
        assertEquals("Los Angeles, CA, USA", concert.location)
        assertTrue(concert.searchText.contains("sober"))
        assertEquals(1, concert.sources.single().versionNumber)
        root.getJSONArray("shows").getJSONObject(0).getJSONArray("sources").getJSONObject(0).put("status", "missing")
        assertThrows(IOException::class.java) { ToolDriveJson.catalog(root) }
    }
}
