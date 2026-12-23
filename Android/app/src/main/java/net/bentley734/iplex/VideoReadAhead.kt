package net.bentley734.iplex

import android.content.Context
import android.net.ConnectivityManager
import android.net.Uri
import androidx.annotation.OptIn
import androidx.media3.common.C
import androidx.media3.common.util.UnstableApi
import androidx.media3.datasource.BaseDataSource
import androidx.media3.datasource.DataSource
import androidx.media3.datasource.DataSpec
import java.io.Closeable
import java.io.File
import java.io.IOException
import java.io.InterruptedIOException
import okhttp3.Call
import okhttp3.Request

/** Scoped to one direct video and player. No persistent URLs, credentials or cache keys. */
@OptIn(UnstableApi::class)
internal class VideoReadAhead private constructor(
    private val directory: File,
    private val network: ConnectivityManager,
) : Closeable {
    private class Range(val buffer: DiskAhead, val headers: Map<String, List<String>>)

    @Volatile private var stopped = false
    @Volatile private var currentCall: Call? = null
    @Volatile private var range: Range? = null

    // Preserve the per-track client, including the HTTPS host and redirect checks.
    fun calls(client: Call.Factory) = object : Call.Factory {
        override fun newCall(request: Request): Call = client.newCall(request).also {
            currentCall = it
            if (stopped) it.cancel()
        }
    }

    fun wrap(url: String, http: DataSource.Factory) = DataSource.Factory {
        object : BaseDataSource(true) {
            private var plain: DataSource? = null
            private var cached: Range? = null
            private var address: Uri? = null

            override fun open(spec: DataSpec): Long {
                if (stopped) throw InterruptedIOException()
                transferInitializing(spec)
                val eligible = spec.uri.toString() == url && spec.httpMethod == DataSpec.HTTP_METHOD_GET &&
                    spec.length == C.LENGTH_UNSET.toLong()
                val existing = range
                val length = if (eligible && existing != null && existing.buffer.seek(spec.position)) {
                    cached = existing
                    existing.buffer.end - spec.position
                } else {
                    // Outside the retained window, let Media3 request the new byte range.
                    range = null
                    existing?.buffer?.close()
                    val upstream = http.createDataSource()
                    plain = upstream
                    val remaining = upstream.open(spec)
                    if (eligible && remaining in 1..(Long.MAX_VALUE - spec.position)) {
                        val headers = upstream.responseHeaders
                        val buffer = start(upstream, spec.position, spec.position + remaining)
                        if (buffer != null) {
                            plain = null // Producer owns and closes this response.
                            cached = Range(buffer, headers)
                            range = cached
                            if (stopped) {
                                buffer.close()
                                throw InterruptedIOException()
                            }
                        }
                    }
                    remaining
                }
                address = spec.uri
                transferStarted(spec)
                return length
            }

            override fun getUri(): Uri? = address
            override fun getResponseHeaders() = cached?.headers ?: plain?.responseHeaders ?: emptyMap()

            override fun read(buffer: ByteArray, offset: Int, length: Int): Int {
                val count = cached?.buffer?.read(buffer, offset, length)
                    ?: checkNotNull(plain).read(buffer, offset, length)
                if (count > 0) bytesTransferred(count)
                return count
            }

            override fun close() {
                try {
                    plain?.close()
                } finally {
                    // Media3 closes and reopens this source during seeks. Retain the window.
                    plain = null
                    cached = null
                    if (address != null) transferEnded()
                    address = null
                }
            }
        }
    }

    private fun start(source: DataSource, position: Long, end: Long): DiskAhead? {
        val call = currentCall ?: return null
        val capacity = DiskAhead.capacity(directory.usableSpace)
        if (stopped || capacity == 0L || network.isActiveNetworkMetered) return null
        return try {
            DiskAhead(directory, capacity, position, end, call::cancel, source::close, source::read) {
                !network.isActiveNetworkMetered
            }
        } catch (_: IOException) {
            null // Keep reading the same response directly if the temporary file cannot be opened.
        }
    }

    override fun close() {
        stopped = true
        currentCall?.cancel()
        range?.buffer?.close()
        range = null
    }

    companion object {
        fun create(context: Context, track: PlayableTrack): VideoReadAhead? {
            if (!DiskAhead.eligible(track)) return null
            val network = context.getSystemService(ConnectivityManager::class.java) ?: return null
            if (network.isActiveNetworkMetered) return null
            return VideoReadAhead(context.cacheDir, network)
        }
    }
}
