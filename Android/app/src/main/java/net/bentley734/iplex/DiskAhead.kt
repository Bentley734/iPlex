package net.bentley734.iplex

import java.io.Closeable
import java.io.EOFException
import java.io.File
import java.io.IOException
import java.io.InterruptedIOException
import java.io.RandomAccessFile
import kotlin.concurrent.thread

/** One open progressive response, one Media3 reader. Never overwrite unread data. */
internal class DiskAhead(
    private val directory: File,
    private val capacity: Long,
    private val start: Long,
    val end: Long,
    private val cancel: () -> Unit,
    private val finish: () -> Unit,
    private val readNetwork: (ByteArray, Int, Int) -> Int,
    private val canPrefetch: () -> Boolean = { true },
) : Closeable {
    private val lock = Object()
    private var head = start
    private var position = start
    private var reserved = 0
    private var closed = false
    private var failure: IOException? = null
    private val temporary = File.createTempFile("video-", ".tmp", directory)
    private val file = try {
        RandomAccessFile(temporary, "rw")
    } finally {
        // Android supports unlinking an open file. No named cache or index survives a crash.
        temporary.delete()
    }

    init {
        thread(name = "iStream video read-ahead", isDaemon = true) {
            try {
                produce()
            } catch (error: Exception) {
                synchronized(lock) {
                    failure = error as? IOException ?: IOException("Streaming interrupted.", error)
                    lock.notifyAll()
                }
            } finally {
                finish()
            }
        }
    }

    private fun produce() {
        val block = ByteArray(64 * 1024)
        var nextCheck = start
        var limit = capacity
        while (head < end) {
            if (head >= nextCheck) {
                if (head - start < capacity && directory.usableSpace < RESERVE + 8 * MIB)
                    throw IOException("Low storage.")
                // Recheck periodically in case Wi-Fi has switched to mobile data.
                limit = if (canPrefetch()) capacity else minOf(capacity, block.size.toLong())
                nextCheck = head + 8 * MIB
            }
            val requested = synchronized(lock) {
                while (!closed && head - position >= limit) lock.wait()
                if (closed) return
                reserved = minOf(block.size.toLong(), end - head, limit - (head - position),
                    capacity - (head - start) % capacity).toInt()
                reserved
            }
            // Never block a cached seek, read or cancellation on a slow server.
            val count = readNetwork(block, 0, requested)
            if (count <= 0) throw EOFException("Incomplete video response.")
            synchronized(lock) {
                if (closed) return
                file.seek((head - start) % capacity)
                file.write(block, 0, count)
                head += count
                reserved = 0
                lock.notifyAll()
            }
        }
    }

    fun seek(target: Long): Boolean = synchronized(lock) {
        if (closed || failure != null || target !in maxOf(start, head - capacity + reserved)..head) return false
        position = target
        lock.notifyAll()
        true
    }

    fun read(buffer: ByteArray, offset: Int, length: Int): Int = synchronized(lock) {
        if (length == 0) return 0
        while (position == head && head < end && failure == null && !closed) {
            try {
                lock.wait()
            } catch (_: InterruptedException) {
                Thread.currentThread().interrupt()
                throw InterruptedIOException()
            }
        }
        if (closed) throw InterruptedIOException()
        if (position == head) {
            failure?.let { throw it }
            return -1
        }
        val index = (position - start) % capacity
        val count = minOf(length.toLong(), head - position, capacity - index).toInt()
        file.seek(index)
        file.readFully(buffer, offset, count)
        position += count
        lock.notifyAll()
        count
    }

    override fun close() {
        synchronized(lock) {
            if (closed) return
            closed = true
            lock.notifyAll()
        }
        cancel()
        try {
            file.close()
        } finally {
            temporary.delete()
        }
    }

    companion object {
        private const val MIB = 1024L * 1024
        private const val RESERVE = 512 * MIB

        fun capacity(free: Long): Long = minOf(2048 * MIB, free / 2, free - RESERVE)
            .takeIf { it >= 32 * MIB } ?: 0L

        fun eligible(track: PlayableTrack): Boolean {
            if (!track.eagerBuffer || !track.video || track.offlineId.isNotEmpty()) return false
            val type = track.mimeType.lowercase()
            val extension = track.url.substringBefore('?').substringAfterLast('.').lowercase()
            return extension !in setOf("m3u8", "mpd") && (type in setOf("video/mp4", "video/x-matroska", "video/webm") ||
                (type.isBlank() && extension in setOf("mp4", "m4v", "mov", "webm", "mkv")))
        }
    }
}
