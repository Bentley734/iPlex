package net.bentley734.iplex

import android.app.Activity
import android.app.PictureInPictureParams
import android.content.pm.PackageManager
import android.util.Rational
import java.lang.ref.WeakReference
import android.content.ComponentName
import android.content.Context
import android.content.Intent
import android.graphics.Color
import android.os.Bundle
import android.view.Gravity
import android.view.View
import android.view.ViewGroup
import android.widget.Button
import android.widget.FrameLayout
import android.widget.LinearLayout
import android.widget.TextView
import androidx.activity.ComponentActivity
import androidx.annotation.OptIn
import androidx.core.content.ContextCompat
import androidx.core.view.ViewCompat
import androidx.core.view.WindowCompat
import androidx.core.view.WindowInsetsCompat
import androidx.media3.common.AudioAttributes
import androidx.media3.common.C
import androidx.media3.common.MimeTypes
import androidx.media3.common.PlaybackException
import androidx.media3.common.Player
import androidx.media3.common.util.UnstableApi
import androidx.media3.exoplayer.DefaultLoadControl
import androidx.media3.exoplayer.ExoPlayer
import androidx.media3.session.MediaController
import androidx.media3.session.SessionToken
import androidx.media3.ui.PlayerView
import com.google.common.util.concurrent.ListenableFuture

@OptIn(UnstableApi::class)
class VideoActivity : ComponentActivity() {
    private lateinit var playerView: PlayerView
    private lateinit var message: TextView
    private lateinit var compatibilityButton: Button
    private var track: PlayableTrack? = null
    private var requestID = ""
    private var player: ExoPlayer? = null
    private var ahead: VideoReadAhead? = null
    private var musicController: ListenableFuture<MediaController>? = null
    private var started = false
    private var compatibility = false
    private var positionMs = 0L
    private var resumePlayback = true
    private var ready = false
    private var ended = false
    private val progress = object : Runnable {
        override fun run() {
            if (player?.isPlaying == true) report("playing")
            if (started) playerView.postDelayed(this, 5000)
        }
    }

    private fun report(state: String) {
        val current = player ?: return
        if (!ready || ended || current.playerError != null) return
        track?.report?.invoke(state, current.currentPosition.coerceAtLeast(0))
        if (state == "ended") ended = true
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        requestID = intent.getStringExtra(REQUEST).orEmpty()
        track = MediaRequests.get(requestID)
        compatibility = savedInstanceState?.getBoolean("compatibility") ?: false
        positionMs = savedInstanceState?.getLong("position") ?: track?.resumeMs ?: 0L
        resumePlayback = savedInstanceState?.getBoolean("playing") ?: true
        val root = FrameLayout(this).apply { setBackgroundColor(Color.BLACK) }
        playerView = PlayerView(this).apply {
            setBackgroundColor(Color.BLACK)
            setShowNextButton(false)
            setShowPreviousButton(false)
            keepScreenOn = true
        }
        root.addView(playerView, FrameLayout.LayoutParams(-1, -1))
        val toolbar = LinearLayout(this).apply {
            orientation = LinearLayout.HORIZONTAL
            gravity = Gravity.CENTER_VERTICAL
            setPadding(8, 4, 8, 4)
            setBackgroundColor(if (intent.getBooleanExtra(OLED, false)) 0xE6000000.toInt() else 0xDD101A2B.toInt())
        }
        toolbar.addView(Button(this).apply { text = "Close"; setOnClickListener { finish() } })
        toolbar.addView(TextView(this).apply {
            text = track?.title ?: "Video"
            setTextColor(Color.WHITE)
            textSize = 16f
            maxLines = 2
        }, LinearLayout.LayoutParams(0, -2, 1f))
        compatibilityButton = Button(this).apply {
            text = "Use Compatibility Mode"
            visibility = if (track?.compatibilityUrl.isNullOrBlank() || compatibility) View.GONE else View.VISIBLE
            setOnClickListener {
                positionMs = player?.currentPosition?.coerceAtLeast(0) ?: positionMs
                compatibility = true
                resumePlayback = true
                startPlayback()
            }
        }
        if (packageManager.hasSystemFeature(PackageManager.FEATURE_PICTURE_IN_PICTURE)) {
            toolbar.addView(Button(this).apply {
                text = "PiP"
                contentDescription = "Picture in picture"
                setOnClickListener {
                    val size = player?.videoSize ?: return@setOnClickListener
                    if (size.width == 0 || size.height == 0) return@setOnClickListener
                    val ratio = (size.width * size.pixelWidthHeightRatio / size.height).coerceIn(.42f, 2.38f)
                    val params = PictureInPictureParams.Builder()
                        .setAspectRatio(Rational((ratio * 1000).toInt(), 1000)).build()
                    runCatching { enterPictureInPictureMode(params) }
                }
            })
        }
        addOnPictureInPictureModeChangedListener { info ->
            val floating = info.isInPictureInPictureMode
            toolbar.visibility = if (floating) View.GONE else View.VISIBLE
            playerView.useController = !floating
            if (floating) library?.get()?.takeIf { !it.isFinishing && it.taskId != taskId }?.moveTaskToBack(true)
        }
        toolbar.addView(compatibilityButton)
        root.addView(toolbar, FrameLayout.LayoutParams(-1, -2, Gravity.TOP))
        message = TextView(this).apply {
            setTextColor(Color.WHITE)
            textSize = 16f
            gravity = Gravity.CENTER
            setPadding(24, 24, 24, 24)
            setBackgroundColor(0xDD000000.toInt())
            visibility = View.GONE
        }
        root.addView(message, FrameLayout.LayoutParams(-1, -2, Gravity.CENTER))
        ViewCompat.setOnApplyWindowInsetsListener(root) { view, insets ->
            val safe = insets.getInsets(WindowInsetsCompat.Type.systemBars() or WindowInsetsCompat.Type.displayCutout())
            view.setPadding(safe.left, safe.top, safe.right, safe.bottom)
            insets
        }
        setContentView(root)
        WindowCompat.getInsetsController(window, root).apply {
            isAppearanceLightStatusBars = false
            isAppearanceLightNavigationBars = false
        }
        if (track == null) showError("Open this video again from your library.")
    }

    override fun onStart() {
        super.onStart()
        started = true
        if (track == null) return
        val future = MediaController.Builder(this,
            SessionToken(this, ComponentName(this, PlaybackService::class.java))).buildAsync()
        musicController = future
        future.addListener({
            if (musicController !== future) {
                MediaController.releaseFuture(future)
                return@addListener
            }
            try { future.get().pause() } catch (_: Exception) { /* Audio focus still protects playback. */ }
            MediaController.releaseFuture(future)
            if (musicController === future) musicController = null
            if (started) startPlayback()
        }, ContextCompat.getMainExecutor(this))
    }

    private fun startPlayback() {
        val original = track ?: return
        val selected = if (compatibility && original.compatibilityUrl.isNotBlank()) {
            original.copy(url = original.compatibilityUrl, mimeType = MimeTypes.APPLICATION_M3U8)
        } else original
        playerView.removeCallbacks(progress)
        ready = false
        ended = false
        playerView.player = null
        ahead?.close()
        player?.release()
        ahead = VideoReadAhead.create(this, selected)
        message.visibility = View.GONE
        compatibilityButton.visibility = if (original.compatibilityUrl.isBlank() || compatibility) View.GONE else View.VISIBLE
        val builder = ExoPlayer.Builder(this)
        if (original.eagerBuffer) {
            builder.setLoadControl(DefaultLoadControl.Builder()
                .setBufferDurationsMs(60_000, 180_000, 8_000, 12_000)
                .setTargetBufferBytes(128 * 1024 * 1024)
                .setPrioritizeTimeOverSizeThresholds(false)
                .build())
        }
        player = builder.setMediaSourceFactory(TrackMediaSourceFactory(this, ahead) { if (it == requestID) selected else null })
            .build().apply {
                setAudioAttributes(AudioAttributes.Builder().setUsage(C.USAGE_MEDIA)
                    .setContentType(C.AUDIO_CONTENT_TYPE_MOVIE).build(), true)
                setHandleAudioBecomingNoisy(true)
                setWakeMode(C.WAKE_MODE_NETWORK)
                addListener(object : Player.Listener {
                    override fun onPlaybackStateChanged(state: Int) {
                        if (state == Player.STATE_READY) { ready = true; ended = false }
                        if (state == Player.STATE_ENDED) report("ended")
                    }
                    override fun onPlayWhenReadyChanged(playWhenReady: Boolean, reason: Int) {
                        if (!playWhenReady) report("paused")
                    }
                    override fun onPositionDiscontinuity(oldPosition: Player.PositionInfo,
                        newPosition: Player.PositionInfo, reason: Int) {
                        if (reason == Player.DISCONTINUITY_REASON_SEEK)
                            report(if (player?.playWhenReady == true) "playing" else "paused")
                    }
                    override fun onPlayerError(error: PlaybackException) {
                        ahead?.close()
                        showError(if (!compatibility && original.compatibilityUrl.isNotBlank())
                            "This version could not be played. Try Use Compatibility Mode."
                        else "This video could not be played. Check your Plex server and its transcoding settings.")
                    }
                })
                setMediaItem(MediaRequests.sessionItem(requestID, selected))
                seekTo(positionMs)
                playWhenReady = resumePlayback
                prepare()
            }
        playerView.player = player
        if (track?.report != null) playerView.postDelayed(progress, 5000)
    }

    private fun showError(text: String) { message.text = text; message.visibility = View.VISIBLE }

    override fun onSaveInstanceState(outState: Bundle) {
        outState.putBoolean("compatibility", compatibility)
        outState.putLong("position", player?.currentPosition?.coerceAtLeast(0) ?: positionMs)
        outState.putBoolean("playing", player?.playWhenReady ?: resumePlayback)
        super.onSaveInstanceState(outState)
    }

    override fun onStop() {
        started = false
        playerView.removeCallbacks(progress)
        report("stopped")
        ready = false
        musicController?.let(MediaController::releaseFuture)
        musicController = null
        ahead?.close()
        ahead = null
        player?.let { positionMs = it.currentPosition.coerceAtLeast(0); resumePlayback = it.playWhenReady; it.release() }
        player = null
        playerView.player = null
        super.onStop()
    }

    override fun onDestroy() {
        if (isFinishing) MediaRequests.forgetVideo(requestID)
        super.onDestroy()
    }

    companion object {
        private var library: WeakReference<Activity>? = null
        private const val REQUEST = "net.bentley734.iplex.video.request"
        private const val OLED = "net.bentley734.iplex.video.oled"
        fun launch(context: Context, track: PlayableTrack, oled: Boolean) {
            val id = MediaRequests.video(track)
            val intent = Intent(context, VideoActivity::class.java).putExtra(REQUEST, id).putExtra(OLED, oled)
            library = (context as? Activity)?.let { WeakReference(it) }
            intent.addFlags(Intent.FLAG_ACTIVITY_NEW_TASK)
            try { context.startActivity(intent) } catch (error: Exception) { MediaRequests.forgetVideo(id); throw error }
        }
    }
}
