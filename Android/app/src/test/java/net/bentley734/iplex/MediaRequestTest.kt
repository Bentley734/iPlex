package net.bentley734.iplex

import org.junit.Assert.assertEquals
import org.junit.Assert.assertFalse
import org.junit.Assert.assertThrows
import org.junit.Assert.assertTrue
import org.junit.Test
import okhttp3.Request
import okhttp3.mockwebserver.MockResponse
import okhttp3.mockwebserver.MockWebServer
import java.io.IOException

class MediaRequestTest {
    private fun track(url: String, headers: Map<String, String> = emptyMap()) =
        PlayableTrack(id = "1", title = "Test", url = url, headers = headers)

    @Test fun queryCredentialMovesToPrivateHeaderWithoutChangingOtherParameters() {
        val request = prepareMediaRequest(track("https://server.plex.direct/video/start.m3u8?path=%2Flibrary%2Fmetadata%2F1&X-Plex-Token=test%2Btoken&quality=1"))
        assertEquals("https://server.plex.direct/video/start.m3u8?path=%2Flibrary%2Fmetadata%2F1&quality=1", request.url)
        assertEquals("test+token", request.headers["X-Plex-Token"])
        assertFalse(request.url.contains("test"))
    }

    @Test fun existingHeaderWinsAndNoQueryCredentialRemains() {
        val request = prepareMediaRequest(track("https://server.plex.direct/audio.flac?x-plex-token=old",
            mapOf("X-Plex-Token" to "current", "X-Plex-Client-Identifier" to "device")))
        assertEquals("https://server.plex.direct/audio.flac", request.url)
        assertEquals("current", request.headers["X-Plex-Token"])
        assertEquals("device", request.headers["X-Plex-Client-Identifier"])
    }

    @Test fun publicRecordingUrlDoesNotInventCredentials() {
        val request = prepareMediaRequest(track("https://archive.org/download/example/track.mp3"))
        assertEquals("https://archive.org/download/example/track.mp3", request.url)
        assertEquals(emptyMap<String, String>(), request.headers)
    }

    @Test fun credentialsNeverMoveToInsecureOrUnexpectedAddresses() {
        for (address in listOf("http://server/audio.mp3", "https://user:password@server/audio.mp3",
            "https://server:70000/audio.mp3", "file:///tmp/audio.mp3", "https://server/audio.mp3#fragment")) {
            assertThrows(IllegalArgumentException::class.java) { prepareMediaRequest(track(address)) }
        }
    }

    @Test fun plexSecureConnectionsCanUseTheirStandardPort() {
        val request = prepareMediaRequest(track("https://server.plex.direct:32400/library/parts/1/file.flac"))
        assertEquals("https://server.plex.direct:32400/library/parts/1/file.flac", request.url)
    }

    @Test fun headerInjectionIsRejectedInHeadersAndLegacyQuery() {
        assertThrows(IllegalArgumentException::class.java) {
            prepareMediaRequest(track("https://server/audio.mp3", mapOf("X-Plex-Token" to "value\r\nInjected: true")))
        }
        assertThrows(IllegalArgumentException::class.java) {
            prepareMediaRequest(track("https://server/audio.mp3?X-Plex-Token=value%0d%0aInjected%3Atrue"))
        }
    }

    @Test fun malformedAddressesProduceNoCredentialInTheError() {
        val error = assertThrows(IllegalArgumentException::class.java) {
            prepareMediaRequest(track("https://server/audio file?X-Plex-Token=private-test-token"))
        }
        assertFalse(error.message.orEmpty().contains("private-test-token"))
    }

    @Test fun playbackHttpClientNeverForwardsCredentialsAcrossRedirects() {
        MockWebServer().use { origin ->
            MockWebServer().use { otherHost ->
                origin.start()
                otherHost.start()
                otherHost.enqueue(MockResponse().setBody("must not be reached"))
                origin.enqueue(MockResponse().setResponseCode(302).setHeader("Location", otherHost.url("/stolen")))
                val request = Request.Builder().url(origin.url("/audio"))
                    .header("X-Plex-Token", "private-test-token").build()
                playbackHttpClient.newCall(request).execute().use { response -> assertEquals(302, response.code) }
                assertEquals(1, origin.requestCount)
                assertEquals(0, otherHost.requestCount)
                assertFalse(playbackHttpClient.followRedirects)
                assertFalse(playbackHttpClient.followSslRedirects)
            }
        }
    }

    @Test fun authenticatedHlsSegmentsAndKeysStayOnTheirExactOrigin() {
        val origin = "https://server.plex.direct:32400/video/start.m3u8"
        assertTrue(mediaRequestAllowed(origin, "https://server.plex.direct:32400/video/segment.ts", true))
        assertFalse(mediaRequestAllowed(origin, "https://other.example/video/segment.ts", true))
        assertFalse(mediaRequestAllowed(origin, "https://server.plex.direct/video/key", true))
        assertFalse(mediaRequestAllowed(origin, "http://server.plex.direct:32400/video/key", true))
        assertTrue(mediaRequestAllowed("https://SERVER.example/video.m3u8", "https://server.example:443/key", true))
        assertTrue(mediaRequestAllowed("https://public.example/audio.m3u8", "https://cdn.example/segment.ts", false))
        assertFalse(mediaRequestAllowed("https://public.example/audio.m3u8", "http://cdn.example/segment.ts", false))
    }

    @Test fun absoluteForeignMediaRequestsAreRejectedBeforeOpeningAConnection() {
        val client = mediaHttpClient(PreparedMediaRequest("https://trusted.example/video.m3u8",
            mapOf("X-Plex-Token" to "private-test-token")))
        val request = Request.Builder().url("https://127.0.0.1:9/segment.ts")
            .header("X-Plex-Token", "private-test-token").build()
        val error = assertThrows(IOException::class.java) { client.newCall(request).execute().close() }
        assertEquals("Authenticated media must stay on its original HTTPS server.", error.message)
    }
}
