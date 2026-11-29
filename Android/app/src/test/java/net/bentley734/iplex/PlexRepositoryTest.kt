package net.bentley734.iplex

import org.json.JSONArray
import org.json.JSONObject
import org.junit.Assert.*
import org.junit.Test
import java.io.IOException

class PlexRepositoryTest {
    @Test fun shortPinRequiresPositiveIdFourCharactersAndLiveExpiry() {
        val pin = PlexJson.pin(JSONObject("""{"id":123,"code":"A7b9","expiresIn":120}"""))
        assertEquals(123L, pin.id)
        assertEquals("A7b9", pin.code)
        assertEquals(120, pin.expiresIn)
        for (json in listOf(
            """{"id":0,"code":"ABCD"}""", """{"id":1,"code":"longer"}""",
            """{"id":1,"code":"AB C"}""", """{"id":1,"code":"ABCD","expiresIn":0}""",
        )) {
            assertThrows(IOException::class.java) { PlexJson.pin(JSONObject(json)) }
        }
    }

    @Test fun serverOriginsRejectCleartextCredentialsLookalikesAndArbitraryPaths() {
        assertTrue(PlexJson.safeBase("https://192-168-1-2.machine.plex.direct:32400"))
        assertTrue(PlexJson.safeBase("https://relay.plex.direct:443/"))
        for (url in listOf(
            "http://machine.plex.direct:32400/", "https://plex.direct.evil.example/",
            "https://evilplex.direct/", "https://user:password@machine.plex.direct/",
            "https://machine.plex.direct/library", "https://machine.plex.direct/?token=secret",
            "https://machine.plex.direct/#fragment", "https://127.0.0.1/",
            "https://machine.plex.direct:70000/", "file:///etc/passwd",
        )) assertFalse(url, PlexJson.safeBase(url))
    }

    @Test fun publishedConnectionsPreferLanThenRemoteThenRelayAndUseServerToken() {
        val servers = PlexJson.servers(JSONArray("""[
          {"clientIdentifier":"server-a","name":"Home","provides":"server,player","accessToken":"server-token",
           "connections":[
             {"uri":"https://relay.plex.direct/","relay":true},
             {"uri":"https://remote.plex.direct:32400/"},
             {"uri":"http://192.168.1.2:32400/","local":true},
             {"uri":"https://local.plex.direct:32400/","local":true}
           ]},
          {"clientIdentifier":"player-only","provides":"player","accessToken":"token","connections":[]}
        ]"""))
        assertEquals(1, servers.size)
        assertEquals("server-token", servers.single().token)
        assertEquals(listOf("https://local.plex.direct:32400/", "https://remote.plex.direct:32400/", "https://relay.plex.direct/"),
            servers.single().connections.map { it.uri })
    }

    @Test fun librariesIncludeMusicMoviesAndShowsButNotPhotos() {
        val root = JSONObject("""{"MediaContainer":{"Directory":[
          {"key":"1","title":"Music","type":"artist"},{"key":"2","title":"Movies","type":"movie"},
          {"key":"3","title":"TV","type":"show"},{"key":"4","title":"Pictures","type":"photo"},
          {"key":"../bad","title":"Bad","type":"movie"}]}}""")
        assertEquals(setOf("1", "2", "3"), PlexJson.libraries(root).map { it.id }.toSet())
        assertThrows(IOException::class.java) { PlexJson.libraries(JSONObject("{}")) }
        assertEquals(emptyList<PlexLibrary>(), PlexJson.libraries(JSONObject("""{"MediaContainer":{"size":0}}""")))
    }

    @Test fun paginationAdvancesByRawRowsEvenWhenSomeEntriesAreRejected() {
        val page = PlexJson.page(JSONObject("""{"MediaContainer":{"totalSize":90,"Metadata":[
          {"ratingKey":"10","title":"Album","type":"album","librarySectionID":"1"},
          {"ratingKey":"11","title":"Wrong library","type":"album","librarySectionID":"2"},
          {"ratingKey":"12","title":"Wrong type","type":"movie"},
          {"ratingKey":"../unsafe","title":"Unsafe","type":"album"}]}}"""), "1", "album", 60)
        assertEquals(listOf("10"), page.items.map { it.id })
        assertEquals(4, page.rawCount)
        assertEquals(64, page.nextStart)
        assertTrue(page.hasMore)
        assertEquals(90, page.total)
    }

    @Test fun emptyPageStopsPaginationEvenWhenServerReportsStaleTotal() {
        val page = PlexJson.page(JSONObject("""{"MediaContainer":{"totalSize":100,"Metadata":[]}}"""), "1", "album", 60)
        assertFalse(page.hasMore)
        assertEquals(60, page.nextStart)
    }

    @Test fun wholeContainerMustBelongToSelectedLibrary() {
        assertThrows(IOException::class.java) {
            PlexJson.page(JSONObject("""{"MediaContainer":{"librarySectionID":"2","Metadata":[]}}"""), "1", "album", 0)
        }
    }

    @Test fun playlistsPreserveRepeatedTrackRowsAndGenresUseStableIds() {
        val tracks = PlexJson.page(JSONObject("""{"MediaContainer":{"Metadata":[
          {"ratingKey":"10","title":"Repeated","type":"track","playlistItemID":"501"},
          {"ratingKey":"10","title":"Repeated","type":"track","playlistItemID":"502"}]}}"""), null, "track", 0)
        assertEquals(2, tracks.items.size)
        assertEquals(listOf("501", "502"), tracks.items.map { it.queueItemId })
        val genres = PlexJson.page(JSONObject("""{"MediaContainer":{"Directory":[
          {"key":"/library/sections/1/all?type=9&genre=42","title":"Rock"}]}}"""), "1", "genre", 0)
        assertEquals("genre:42", genres.items.single().id)
    }

    @Test fun partsRejectTraversalAndEmbeddedCredentialsButKeepEncodedFilenames() {
        assertTrue(PlexJson.safePart("/library/parts/123/456/album%20track.flac"))
        for (path in listOf(
            "https://evil.example/library/parts/1/a.mp3", "/library/parts/1/../token",
            "/library/parts/1/%2e%2e/token", "/library/parts/1/%252e%252e/token",
            "/library/parts/1/a.mp3?X-Plex-Token=secret", "/library/parts/1/a.mp3#bad",
            "/library/parts/1/a%5cb.mp3", "/library/parts/1/a//b.mp3",
        )) assertFalse(path, PlexJson.safePart(path))
    }

    @Test fun imagePolicyAndTokensCannotInjectUrlsOrHeaders() {
        assertTrue(PlexJson.safeImage("/library/metadata/12/thumb/123"))
        assertTrue(PlexJson.safeImage("/playlists/3/composite"))
        assertFalse(PlexJson.safeImage("https://evil.example/poster.jpg"))
        assertFalse(PlexJson.safeImage("/library/metadata/12/thumb?url=https://evil.example"))
        assertTrue(PlexJson.validToken("opaque-token_123.JWT~part"))
        assertFalse(PlexJson.validToken("secret\r\nInjected: yes"))
        assertFalse(PlexJson.validToken(""))
    }
}
