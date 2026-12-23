package net.bentley734.iplex

import android.content.ComponentName
import android.content.Context
import androidx.core.content.ContextCompat
import androidx.media3.common.C
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.session.MediaController
import androidx.media3.session.SessionToken
import kotlinx.coroutines.CoroutineScope
import kotlinx.coroutines.Dispatchers
import kotlinx.coroutines.SupervisorJob
import kotlinx.coroutines.cancel
import kotlinx.coroutines.delay
import kotlinx.coroutines.flow.MutableStateFlow
import kotlinx.coroutines.flow.StateFlow
import kotlinx.coroutines.flow.asStateFlow
import kotlinx.coroutines.isActive
import kotlinx.coroutines.launch

/** Releasing a screen's controller leaves the service and its music playing. */
class PlaybackClient(context: Context) {
    private val scope = CoroutineScope(SupervisorJob() + Dispatchers.Main.immediate)
    private val mutableState = MutableStateFlow(PlaybackState())
    val state: StateFlow<PlaybackState> = mutableState.asStateFlow()
    private var controller: MediaController? = null
    private var released = false
    private val pending = mutableListOf<(MediaController) -> Unit>()
    private val future = MediaController.Builder(context.applicationContext,
        SessionToken(context, ComponentName(context, PlaybackService::class.java))).buildAsync()
    private val listener = object : Player.Listener {
        override fun onEvents(player: Player, events: Player.Events) = refresh()
        override fun onPlayerError(error: PlaybackException) {
            mutableState.value = mutableState.value.copy(buffering = false, playing = false,
                error = "This track could not be played. Check the server connection or choose another track.")
        }
    }

    init {
        future.addListener({
            if (!released) {
                try {
                    controller = future.get().also { it.addListener(listener) }
                    pending.toList().also { pending.clear() }.forEach { action -> controller?.let(action) }
                    refresh()
                } catch (_: Exception) {
                    pending.clear()
                    mutableState.value = PlaybackState(error = "The audio player could not start. Reopen iPlex to try again.")
                }
            }
        }, ContextCompat.getMainExecutor(context))
        scope.launch {
            while (isActive) { refresh(); delay(500) }
        }
    }

    fun play(tracks: List<PlayableTrack>, index: Int = 0, position: Long = 0L) {
        if (tracks.isEmpty()) return
        command { player ->
            try {
                val items = MediaRequests.replaceAudio(tracks)
                player.setMediaItems(items, index.coerceIn(items.indices), position.coerceAtLeast(0))
                player.prepare()
                player.play()
                mutableState.value = mutableState.value.copy(error = "")
            } catch (_: Exception) {
                mutableState.value = mutableState.value.copy(error = "This album has no playable secure media address.")
            }
        }
    }

    fun toggle() = command { player ->
        when {
            player.mediaItemCount == 0 -> Unit
            player.playerError != null || player.playbackState == Player.STATE_IDLE -> {
                player.prepare()
                player.play()
            }
            player.playbackState == Player.STATE_ENDED -> {
                player.seekToDefaultPosition()
                player.play()
            }
            player.playWhenReady -> player.pause()
            else -> player.play()
        }
    }
    fun next() = command { if (it.hasNextMediaItem()) it.seekToNextMediaItem() }
    fun previous() = command { it.seekToPrevious() }
    fun seekTo(ms: Long) = command { player ->
        player.seekTo(ms.coerceAtLeast(0).let { if (player.duration > 0) it.coerceAtMost(player.duration) else it })
    }
    fun stop() = command { it.stop(); it.clearMediaItems() }

    fun release() {
        if (released) return
        released = true
        pending.clear()
        controller?.removeListener(listener)
        controller = null
        MediaController.releaseFuture(future)
        scope.cancel()
    }

    private fun command(action: (MediaController) -> Unit) {
        if (released) return
        controller?.let { action(it); refresh() } ?: pending.add(action)
    }

    private fun refresh() {
        val player = controller ?: return
        val item = player.currentMediaItem
        val track = item?.mediaId?.let(MediaRequests::get)
        val duration = player.duration.takeIf { it != C.TIME_UNSET && it >= 0 } ?: track?.durationMs ?: 0
        mutableState.value = PlaybackState(
            connected = true,
            playing = player.isPlaying,
            title = item?.mediaMetadata?.title?.toString() ?: track?.title.orEmpty(),
            artist = item?.mediaMetadata?.artist?.toString() ?: track?.artist.orEmpty(),
            artwork = track?.artwork.orEmpty(),
            positionMs = player.currentPosition.coerceAtLeast(0),
            durationMs = duration,
            canNext = player.hasNextMediaItem(),
            canPrevious = player.hasPreviousMediaItem() || player.currentPosition > 3_000,
            buffering = player.playbackState == Player.STATE_BUFFERING,
            error = if (player.playerError != null) mutableState.value.error.ifEmpty {
                "This track could not be played. Check the server connection or choose another track."
            } else "",
        )
    }
}
