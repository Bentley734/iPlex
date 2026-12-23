package net.bentley734.iplex

import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test

class StreamCatalogTest {
    @Test fun movieIdsBeatTitleAndConflictingIdsBlockFallback() {
        val title = StreamCatalog.cinema(JSONObject("""{"type":"movie","id":"tt42","name":"A & B","releaseInfo":"2024–","moviedb_id":55}"""))!!
        val wrong = JSONObject("""{"type":"movie","ratingKey":"1","title":"A and B","year":2024,"Guid":[{"id":"imdb://tt99"}]}""")
        val exact = JSONObject("""{"type":"movie","ratingKey":"2","title":"Translated","Guid":[{"id":"imdb://tt42"}]}""")
        assertSame(exact, StreamCatalog.match(title, listOf(wrong, exact)))
        assertNull(StreamCatalog.match(title, listOf(wrong)))
        exact.put("guid", "tmdb://66")
        assertNull(StreamCatalog.match(title, listOf(exact)))
        assertEquals(2024, title.year)
    }

    @Test fun animeMatchesOriginalNameAndYearWithoutGuessingBetweenRemakes() {
        val title = StreamCatalog.anime(JSONObject("""{"id":34,"format":"TV","title":{"english":"Sky","romaji":"Sora"},
            "startDate":{"year":2021},"episodes":24,"nextAiringEpisode":{"episode":6}}"""))!!
        assertEquals(5, title.episodes)
        val show = JSONObject("""{"ratingKey":"14","type":"show","title":"Sora","year":2021}""")
        assertSame(show, StreamCatalog.match(title, listOf(show)))
        assertNull(StreamCatalog.match(title, listOf(show, JSONObject(show.toString()).put("ratingKey", "15"))))
        assertNull(StreamCatalog.match(title, listOf(show.put("year", 2001))))
    }

    @Test fun watchlistKeepsPortableIdentityOnly() {
        val title = StreamTitle("anilist:42", "Title", true, 2023, "Alias", "https://art.invalid/?token=secret", episodes = 5)
        assertFalse(title.saved().toString().contains("secret"))
        val restored = StreamTitle.restore(title.saved())
        assertEquals(title.key, restored.key)
        assertEquals(title.original, restored.original)
        assertEquals(5, restored.episodes)
    }

    @Test fun addonsAreHttpsOnlyAndNeverOverridePlex() {
        assertEquals("https://addon.invalid/path", StreamCatalog.manifestPath("https://addon.invalid/path/manifest.json"))
        for (bad in listOf("http://bad.invalid/manifest.json", "file:///manifest.json", "https://u:p@bad.invalid/manifest.json"))
            assertThrows(IllegalArgumentException::class.java) { StreamCatalog.manifestPath(bad) }
        val addons = StreamCatalog.sources(JSONObject("""{"streams":[
            {"url":"https://cdn.invalid/clip.mp4"},{"url":"file:///local"},{"url":"http://bad.invalid/"},
            {"url":"https://cdn.invalid/clip.mp4"},{"url":"https://cdn.invalid/v?X-Plex-Token=secret"},{"infoHash":"ignored"}]}"""), "Clip")
        assertEquals(1, addons.size)
        val plex = StreamSource("Plex", PlayableTrack("9", "Clip", url = "https://server.plex.direct/library/parts/1/clip.mp4"), true)
        assertEquals(listOf(plex, addons.single()), StreamCatalog.ordered(listOf(plex), addons))
    }

    @Test fun progressIsInMillisecondsAndDismissDoesNotMarkWatched() {
        val page = PlexJson.page(JSONObject("""{"MediaContainer":{"Metadata":[
            {"type":"episode","ratingKey":"31","title":"Episode","viewOffset":61500,"duration":1800000}]}}"""), "3", "episode", 0)
        assertEquals(61500L, page.items.single().resumeMs)
        assertEquals(0L, resumeOffset(4000, 90000))
        assertEquals(0L, resumeOffset(90000, 90000))
        val pause = WatchCommand.report("31", 1800000, "paused", 82125)
        assertEquals("82125", pause.values["time"])
        assertEquals("/library/metadata/31", pause.values["key"])
        assertEquals("POST", pause.method)
        assertEquals("/:/scrobble", WatchCommand.report("31", 1800000, "ended", 1800000).path)
        assertEquals("PUT", WatchCommand.dismiss("31").method)
        assertEquals("/actions/removeFromContinueWatching", WatchCommand.dismiss("31").path)
        assertThrows(IllegalArgumentException::class.java) { WatchCommand.dismiss("../31") }
    }
}
