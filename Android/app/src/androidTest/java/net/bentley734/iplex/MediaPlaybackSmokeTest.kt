package net.bentley734.iplex

import androidx.lifecycle.Lifecycle
import androidx.test.ext.junit.rules.ActivityScenarioRule
import androidx.test.ext.junit.runners.AndroidJUnit4
import androidx.test.platform.app.InstrumentationRegistry
import java.util.concurrent.atomic.AtomicReference
import kotlin.math.abs
import kotlinx.coroutines.delay
import kotlinx.coroutines.runBlocking
import kotlinx.coroutines.TimeoutCancellationException
import kotlinx.coroutines.withTimeout
import org.junit.Assert.assertTrue
import org.junit.Rule
import org.junit.Test
import org.junit.runner.RunWith

/**
 * Live network smoke test: the trusted bundled Tool Drive show resolves a public
 * MP3, then Media3 decodes only a few seconds. No Plex account is used. An
 * unavailable resolver/stream is a test failure, not an ignored result.
 */
@RunWith(AndroidJUnit4::class)
class MediaPlaybackSmokeTest {
    @get:Rule val activity = ActivityScenarioRule(MainActivity::class.java)

    @Test fun publicRecordingPlaysSeeksAndContinuesInBackground(): Unit = runBlocking {
        val instrumentation = InstrumentationRegistry.getInstrumentation()
        val context = instrumentation.targetContext
        var client: PlaybackClient? = null
        var phase = "Resolving the public recording"
        try {
            withTimeout(45_000) {
                val repository = ToolDriveRepository(context)
                val show = repository.shows().firstOrNull { it.date == "1991-09-05" }
                    ?: throw AssertionError("The trusted smoke-test concert is missing from the bundled catalog.")
                val source = show.sources.firstOrNull { it.versionNumber == 1 }
                    ?: throw AssertionError("The trusted smoke-test recording is missing from the bundled catalog.")
                val tracks = repository.tracks(show, source)
                assertTrue("The public concert must provide a real queue.", tracks.size > 1)
                assertTrue("The public concert must not carry Plex credentials.", tracks.all { it.headers.isEmpty() })
                val player = main { PlaybackClient(context).also { client = it; it.play(tracks) } }

                phase = "Initial audio playback"
                val initial = await(player, "Initial audio playback") {
                    it.connected && it.playing && it.positionMs > 500 && it.durationMs > 5_000
                }
                assertTrue("The real queue must support Next.", initial.canNext)

                main { player.toggle() }
                phase = "Pause acknowledgement"
                val firstPaused = await(player, phase) { !it.playing && !it.buffering }
                // MediaController masks pause immediately, before the service's
                // final position arrives. Allow two 500 ms client poll ticks,
                // then measure a separate interval from that fresh baseline.
                delay(1_000)
                val paused = await(player, phase) { it.connected && !it.playing && !it.buffering }
                phase = "Paused position stability"
                delay(750)
                val afterPause = player.state.value
                val pauseDelta = afterPause.positionMs - paused.positionMs
                assertTrue("Paused audio must stop advancing after acknowledgement " +
                    "(initialMs=${firstPaused.positionMs}, baselineMs=${paused.positionMs}, " +
                    "afterMs=${afterPause.positionMs}, deltaMs=$pauseDelta, connected=${afterPause.connected}, " +
                    "playing=${afterPause.playing}, buffering=${afterPause.buffering}, hasError=${afterPause.error.isNotEmpty()}).",
                    afterPause.connected && !afterPause.playing && !afterPause.buffering && afterPause.error.isEmpty() && abs(pauseDelta) < 250)

                main { player.toggle() }
                phase = "Resume"
                await(player, "Resume") { it.playing && it.positionMs > paused.positionMs + 250 }

                // Seek a short distance into this file rather than downloading it.
                val target = minOf(4_000L, initial.durationMs - 1_000)
                main { player.seekTo(target) }
                phase = "Seek"
                await(player, "Seek") { it.playing && abs(it.positionMs - target) < 1_500 }

                activity.scenario.moveToState(Lifecycle.State.CREATED)
                phase = "Background playback"
                val backgroundStart = player.state.value.positionMs
                await(player, "Background playback") { it.playing && it.positionMs > backgroundStart + 1_000 }
            }
        } catch (_: TimeoutCancellationException) {
            val state = client?.state?.value
            throw AssertionError("Live media smoke test exceeded 45 seconds during $phase " +
                "(connected=${state?.connected}, playing=${state?.playing}, buffering=${state?.buffering}, positionMs=${state?.positionMs}).")
        } finally {
            // Even a network timeout must stop the real stream and release the
            // test controller; the service is never left playing after this test.
            main { client?.stop(); client?.release() }
        }
    }

    private suspend fun await(player: PlaybackClient, phase: String, predicate: (PlaybackState) -> Boolean): PlaybackState {
        while (true) {
            val state = player.state.value
            if (state.error.isNotEmpty()) throw AssertionError("$phase failed: ${state.error}")
            if (predicate(state)) return state
            delay(100)
        }
    }

    private fun <T> main(block: () -> T): T {
        val result = AtomicReference<Result<T>>()
        InstrumentationRegistry.getInstrumentation().runOnMainSync { result.set(runCatching(block)) }
        return result.get().getOrThrow()
    }
}
