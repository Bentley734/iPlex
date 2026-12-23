package net.bentley734.iplex

import java.io.ByteArrayInputStream
import java.io.EOFException
import java.io.InterruptedIOException
import java.util.concurrent.CountDownLatch
import java.util.concurrent.TimeUnit
import java.util.concurrent.atomic.AtomicBoolean
import java.util.concurrent.atomic.AtomicInteger
import kotlin.concurrent.thread
import org.junit.Assert.*
import org.junit.Rule
import org.junit.Test
import org.junit.rules.TemporaryFolder

class DiskAheadTest {
    @get:Rule val directory = TemporaryFolder()

    @Test fun onlyDirectStreamingVideoIsEligible() {
        val video = PlayableTrack("id", "title", url = "https://example.org/film.mkv?x=1",
            video = true, eagerBuffer = true)
        assertTrue(DiskAhead.eligible(video))
        assertTrue(DiskAhead.eligible(video.copy(url = "https://example.org/part", mimeType = "video/mp4")))
        assertFalse(DiskAhead.eligible(video.copy(eagerBuffer = false)))
        assertFalse(DiskAhead.eligible(video.copy(video = false)))
        assertFalse(DiskAhead.eligible(video.copy(offlineId = "saved")))
        assertFalse(DiskAhead.eligible(video.copy(mimeType = "application/x-mpegURL")))
        assertFalse(DiskAhead.eligible(video.copy(url = "https://example.org/live.m3u8?x=.mp4")))
    }

    @Test fun leavesFreeStorageAndLimitsTheWindow() {
        val mib = 1024L * 1024
        assertEquals(0, DiskAhead.capacity(530 * mib))
        assertEquals(88 * mib, DiskAhead.capacity(600 * mib))
        assertEquals(1024 * mib, DiskAhead.capacity(2048 * mib))
        assertEquals(2048 * mib, DiskAhead.capacity(16384 * mib))
    }

    @Test(timeout = 5000) fun fetchesWhilePausedAndReusesBytesOnSeek() {
        val data = ByteArray(170003) { (it * 7).toByte() }
        val source = ByteArrayInputStream(data)
        val finished = CountDownLatch(1)
        val start = 400_000L
        DiskAhead(directory.root, data.size.toLong(), start, start + data.size,
            {}, finished::countDown, source::read).use { disk ->
            assertTrue(finished.await(2, TimeUnit.SECONDS))
            assertEquals(0, source.available())
            assertFalse(disk.seek(start - 1))
            assertFalse(disk.seek(disk.end + 1))
            assertTrue(disk.seek(start + 2500))
            assertArrayEquals(data.copyOfRange(2500, 3800), disk.bytes(1300))
            assertTrue(disk.seek(start))
            assertArrayEquals(data, disk.bytes(data.size))
            assertEquals(-1, disk.read(ByteArray(1), 0, 1))
        }
        assertTrue(directory.root.listFiles()!!.isEmpty())
    }

    @Test(timeout = 5000) fun rollingWindowWithBackpressurePreservesUnreadData() {
        val data = ByteArray(12345) { it.toByte() }
        val source = ByteArrayInputStream(data)
        val first = CountDownLatch(1)
        val capacity = 67L
        DiskAhead(directory.root, capacity, 0, data.size.toLong(), {}, {}, { bytes, offset, size ->
            source.read(bytes, offset, size).also { first.countDown() }
        }).use { disk ->
            assertTrue(first.await(2, TimeUnit.SECONDS))
            assertEquals(data.size - capacity, source.available().toLong())
            assertArrayEquals(data, disk.bytes(data.size))
            assertFalse(disk.seek(data.size - capacity - 1))
            assertTrue(disk.seek(data.size - capacity))
            assertArrayEquals(data.takeLast(capacity.toInt()).toByteArray(), disk.bytes(capacity.toInt()))
        }
    }

    @Test(timeout = 5000) fun truncatedResponseSurfacesAfterBufferedBytes() {
        val source = ByteArrayInputStream(byteArrayOf(9, 8, 7))
        DiskAhead(directory.root, 100, 0, 100, {}, {}, source::read).use { disk ->
            assertArrayEquals(byteArrayOf(9, 8, 7), disk.bytes(3))
            assertThrows(EOFException::class.java) { disk.bytes(1) }
            assertFalse(disk.seek(0))
        }
    }

    @Test(timeout = 5000) fun cancellationReleasesBlockedReaderAndClosesTheSingleResponse() {
        val reading = CountDownLatch(1)
        val release = CountDownLatch(1)
        val finished = CountDownLatch(1)
        val cancelled = AtomicInteger()
        val interrupted = AtomicBoolean()
        val disk = DiskAhead(directory.root, 100, 0, 100,
            { cancelled.incrementAndGet(); release.countDown() }, finished::countDown, { _, _, _ ->
                reading.countDown()
                release.await(2, TimeUnit.SECONDS)
                -1
            })
        disk.use {
            assertTrue(reading.await(2, TimeUnit.SECONDS))
            val reader = thread(isDaemon = true) {
                try { disk.bytes(1) } catch (_: InterruptedIOException) { interrupted.set(true) }
            }
            disk.close()
            reader.join(1500)
            assertTrue(interrupted.get())
            assertTrue(finished.await(2, TimeUnit.SECONDS))
        }
        assertEquals(1, cancelled.get())
        assertTrue(directory.root.listFiles()!!.isEmpty())
    }

    private fun DiskAhead.bytes(count: Int) = ByteArray(count).also { buffer ->
        var offset = 0
        while (offset < count) {
            val length = read(buffer, offset, minOf(37, count - offset))
            assertTrue(length > 0)
            offset += length
        }
    }
}
