package net.bentley734.iplex

import android.app.PendingIntent
import android.content.Context
import android.content.Intent
import androidx.annotation.OptIn
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MediaItem
import androidx.media3.common.MediaMetadata
import androidx.media3.common.MimeTypes
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.Timeline
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.DefaultDataSource
import androidx.media3.datasource.okhttp.OkHttpDataSource
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.exoplayer.drm.DrmSessionManagerProvider
import androidx.media3.exoplayer.source.DefaultMediaSourceFactory
import androidx.media3.exoplayer.source.MediaSource
import androidx.media3.exoplayer.upstream.LoadErrorHandlingPolicy
import androidx.media3.session.MediaSession
import androidx.media3.session.MediaSessionService
import java.net.URI
import java.net.URLDecoder
import java.io.IOException
import java.util.UUID
import java.util.concurrent.ConcurrentHashMap
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicLong
import okhttp3.OkHttpClient

/** Credentials stay in this process; intents and session metadata contain opaque IDs only. */
internal object MediaRequests {
    private data class AudioRequest(val track: PlayableTrack, val generation: Long)
    private val audio = ConcurrentHashMap<String, AudioRequest>()
    private val videos = ConcurrentHashMap<String, PlayableTrack>()
    private val generation = AtomicLong()
    private var appliedGeneration = 0L

    fun replaceAudio(tracks: List<PlayableTrack>): List<MediaItem> {
        require(tracks.size <= 10_000) { "The queue is too large." }
        // Validate every request before replacing the running queue.
        tracks.forEach(::prepareMediaRequest)
        val next = tracks.associateBy { UUID.randomUUID().toString() }
        val serial = generation.incrementAndGet()
        next.forEach { (id, track) -> audio[id] = AudioRequest(track, serial) }
        return next.map { (id, track) -> sessionItem(id, track) }
    }

    fun get(id: String): PlayableTrack? = audio[id]?.track ?: videos[id]
    fun clearAudio() = audio.clear()
    fun acknowledgeQueue(ids: List<String>) {
        // A controller may have registered another queue while its previous
        // command is still in transit. Only retire generations already applied.
        ids.mapNotNull { audio[it]?.generation }.maxOrNull()?.let { appliedGeneration = maxOf(appliedGeneration, it) }
        audio.entries.removeAll { (_, request) ->
            request.generation < appliedGeneration || (ids.isEmpty() && request.generation == appliedGeneration)
        }
    }
    fun useCompatibility(id: String): Boolean {
        val request = audio[id] ?: return false
        val current = request.track
        if (current.compatibilityUrl.isBlank()) return false
        val fallback = current.copy(url = current.compatibilityUrl, compatibilityUrl = "",
            mimeType = MimeTypes.APPLICATION_M3U8)
        return try {
            prepareMediaRequest(fallback)
            audio[id] = request.copy(track = fallback)
            true
        } catch (_: Exception) { false }
    }
    fun video(track: PlayableTrack): String {
        if (track.offlineId.isEmpty()) prepareMediaRequest(track) else require(track.video && track.url.isEmpty())
        return UUID.randomUUID().toString().also { videos[it] = track }
    }
    fun forgetVideo(id: String) { videos.remove(id) }

    fun sessionItem(id: String, track: PlayableTrack): MediaItem = MediaItem.Builder()
        .setMediaId(id)
        .setUri("iplex://media/$id")
        .setMediaMetadata(MediaMetadata.Builder()
            .setTitle(track.title)
            .setArtist(track.artist)
            .setAlbumTitle(track.album)
            .setMediaType(if (track.video) MediaMetadata.MEDIA_TYPE_VIDEO else MediaMetadata.MEDIA_TYPE_MUSIC)
            .build())
        .build()
}

internal data class PreparedMediaRequest(val url: String, val headers: Map<String, String>)

// A Plex credential must not follow a redirect to another host, including HLS
// manifests, segments, and keys. The repository supplies final trusted URLs.
internal val playbackHttpClient: OkHttpClient = OkHttpClient.Builder()
    .followRedirects(false)
    .followSslRedirects(false)
    .connectTimeout(15, TimeUnit.SECONDS)
    .readTimeout(30, TimeUnit.SECONDS)
    .build()

internal fun mediaRequestAllowed(origin: String, target: String, authenticated: Boolean): Boolean = try {
    val source = URI(origin)
    val request = URI(target)
    request.scheme.equals("https", true) && !request.host.isNullOrBlank() && request.rawUserInfo == null &&
        (!authenticated || (source.scheme.equals(request.scheme, true) && source.host.equals(request.host, true) &&
            (if (source.port == -1) 443 else source.port) == (if (request.port == -1) 443 else request.port)))
} catch (_: Exception) { false }

internal fun mediaHttpClient(request: PreparedMediaRequest): OkHttpClient = playbackHttpClient.newBuilder()
    .addInterceptor { chain ->
        val target = chain.request()
        val authenticated = listOf("X-Plex-Token", "Authorization", "Cookie").any {
            target.header(it) != null || request.headers.keys.any { key -> key.equals(it, true) }
        }
        if (!mediaRequestAllowed(request.url, target.url.toString(), authenticated)) {
            throw IOException("Authenticated media must stay on its original HTTPS server.")
        }
        chain.proceed(target)
    }
    .build()

/** Also removes legacy query credentials before URLs enter Media3's public metadata. */
internal fun prepareMediaRequest(track: PlayableTrack): PreparedMediaRequest {
    val address = try { URI(track.url) } catch (_: Exception) {
        throw IllegalArgumentException("A secure media address is required.")
    }
    require(address.scheme.equals("https", true) && !address.host.isNullOrBlank() &&
        address.rawUserInfo == null && address.rawFragment == null && (address.port == -1 || address.port in 1..65535)) {
        "A secure media address is required."
    }
    val headers = track.headers.toMutableMap()
    require(headers.all { (key, value) -> key.matches(Regex("[A-Za-z0-9-]+")) &&
        value.none { it == '\r' || it == '\n' || it.code < 32 } }) { "Invalid media request headers." }
    val query = address.rawQuery?.split('&')?.filter { part ->
        val key = URLDecoder.decode(part.substringBefore('='), "UTF-8")
        if (!key.equals("X-Plex-Token", true)) true else {
            if (headers.keys.none { it.equals("X-Plex-Token", true) }) {
                headers["X-Plex-Token"] = URLDecoder.decode(part.substringAfter('=', ""), "UTF-8")
            }
            false
        }
    }
    require(headers.values.none { value -> value.any { it == '\r' || it == '\n' || it.code < 32 } }) {
        "Invalid media request headers."
    }
    val base = track.url.substringBefore('?')
    return PreparedMediaRequest(base + (query?.takeIf { it.isNotEmpty() }?.joinToString("&", "?") ?: ""), headers)
}

/** A separate HTTP factory for every item keeps its headers scoped to that media source. */
@OptIn(UnstableApi::class)
internal class TrackMediaSourceFactory(
    private val context: Context,
    private val ahead: VideoReadAhead? = null,
    private val lookup: (String) -> PlayableTrack? = MediaRequests::get,
) : MediaSource.Factory {
    private var drm: DrmSessionManagerProvider? = null
    private var policy: LoadErrorHandlingPolicy? = null

    override fun createMediaSource(mediaItem: MediaItem): MediaSource {
        val track = requireNotNull(lookup(mediaItem.mediaId)) { "Open this item again from your library." }
        if (track.offlineId.isNotEmpty()) {
            val file = VideoFiles.file(context, track.offlineId)
            require(track.video && track.url.isEmpty() && file.isFile)
            return DefaultMediaSourceFactory(context).createMediaSource(mediaItem.buildUpon()
                .setUri(android.net.Uri.fromFile(file)).setMimeType(MimeTypes.VIDEO_MP4).build())
        }
        val request = prepareMediaRequest(track)
        val client = mediaHttpClient(request)
        val http = OkHttpDataSource.Factory(ahead?.calls(client) ?: client)
            .setUserAgent("iPlex Android")
            .setDefaultRequestProperties(request.headers)
        val source = ahead?.wrap(request.url, http) ?: http
        val factory = DefaultMediaSourceFactory(DefaultDataSource.Factory(context, source))
        drm?.let(factory::setDrmSessionManagerProvider)
        policy?.let(factory::setLoadErrorHandlingPolicy)
        return factory.createMediaSource(mediaItem.buildUpon()
            .setUri(request.url)
            .setMimeType(track.mimeType.ifBlank { null })
            .build())
    }

    override fun getSupportedTypes(): IntArray = DefaultMediaSourceFactory(context).supportedTypes
    override fun setDrmSessionManagerProvider(provider: DrmSessionManagerProvider): MediaSource.Factory = apply { drm = provider }
    override fun setLoadErrorHandlingPolicy(policy: LoadErrorHandlingPolicy): MediaSource.Factory = apply { this.policy = policy }
}

@OptIn(UnstableApi::class)
class PlaybackService : MediaSessionService() {
    private var session: MediaSession? = null
    private val handler = android.os.Handler(android.os.Looper.getMainLooper())
    private fun rememberAudio(player: Player) {
        val request = player.currentMediaItem?.mediaId ?: return
        val track = MediaRequests.get(request) ?: return
        ListeningPoint.capture(this, request, track, player.currentPosition, player.playbackState == Player.STATE_ENDED)
    }
    private val tick = object : Runnable {
        override fun run() {
            val player = session?.player ?: return
            if (player.isPlaying) rememberAudio(player)
            handler.postDelayed(this, 5000)
        }
    }

    override fun onCreate() {
        super.onCreate()
        val player = ExoPlayer.Builder(this)
            .setMediaSourceFactory(TrackMediaSourceFactory(this))
            .build().apply {
                setAudioAttributes(AudioAttributes.Builder()
                    .setUsage(C.USAGE_MEDIA).setContentType(C.AUDIO_CONTENT_TYPE_MUSIC).build(), true)
                setHandleAudioBecomingNoisy(true)
                setWakeMode(C.WAKE_MODE_NETWORK)
            }
        player.addListener(object : Player.Listener {
            override fun onIsPlayingChanged(isPlaying: Boolean) {
                if (!isPlaying) rememberAudio(player)
            }
            override fun onPlaybackStateChanged(playbackState: Int) {
                if (playbackState == Player.STATE_ENDED) rememberAudio(player)
            }
            override fun onTimelineChanged(timeline: Timeline, reason: Int) {
                MediaRequests.acknowledgeQueue((0 until player.mediaItemCount).map { player.getMediaItemAt(it).mediaId })
            }
            override fun onPlayerError(error: PlaybackException) {
                val item = player.currentMediaItem ?: return
                if (error.errorCode !in CODEC_ERRORS || !MediaRequests.useCompatibility(item.mediaId)) return
                val position = player.currentPosition.coerceAtLeast(0)
                val index = player.currentMediaItemIndex
                val resume = player.playWhenReady
                // Changing the synthetic URI forces a fresh media source while
                // retaining the queue and keeping the real request private.
                player.replaceMediaItem(index, item.buildUpon().setUri("iplex://compat/${item.mediaId}").build())
                player.seekTo(index, position)
                player.prepare()
                player.playWhenReady = resume
            }
        })
        val builder = MediaSession.Builder(this, player)
        packageManager.getLaunchIntentForPackage(packageName)?.let { intent ->
            builder.setSessionActivity(PendingIntent.getActivity(this, 0, intent,
                PendingIntent.FLAG_UPDATE_CURRENT or PendingIntent.FLAG_IMMUTABLE))
        }
        session = builder.build()
        handler.postDelayed(tick, 5000)
    }

    override fun onGetSession(controllerInfo: MediaSession.ControllerInfo): MediaSession? =
        session?.takeIf { controllerInfo.uid == applicationInfo.uid || controllerInfo.isTrusted }

    override fun onTaskRemoved(rootIntent: Intent?) {
        val player = session?.player
        if (player == null || !player.playWhenReady || player.mediaItemCount == 0 ||
            player.playbackState == androidx.media3.common.Player.STATE_ENDED) stopSelf()
    }

    override fun onDestroy() {
        handler.removeCallbacks(tick)
        session?.run { rememberAudio(player); player.release(); release() }
        session = null
        MediaRequests.clearAudio()
        super.onDestroy()
    }

    companion object {
        private val CODEC_ERRORS = setOf(
            PlaybackException.ERROR_CODE_DECODER_INIT_FAILED,
            PlaybackException.ERROR_CODE_DECODER_QUERY_FAILED,
            PlaybackException.ERROR_CODE_DECODING_FAILED,
            PlaybackException.ERROR_CODE_DECODING_FORMAT_EXCEEDS_CAPABILITIES,
            PlaybackException.ERROR_CODE_DECODING_FORMAT_UNSUPPORTED,
            PlaybackException.ERROR_CODE_PARSING_CONTAINER_UNSUPPORTED,
        )
    }
}
