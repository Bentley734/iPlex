package net.bentley734.iplex

import android.content.Context
import android.content.SharedPreferences
import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.Close
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import org.json.JSONObject

internal data class ListeningPoint(
    val id: String, val title: String, val occurrence: String, val position: Long,
    val parent: String, val type: String, val request: String,
) {
    fun index(tracks: List<PlayableTrack>) = tracks.indexOfFirst {
        it.id == id && (occurrence.isBlank() || it.queueItemId == occurrence)
    }
    fun encode() = JSONObject().put("id", id).put("title", title).put("occurrence", occurrence)
        .put("position", position).put("parent", parent).put("type", type).put("request", request).toString()
    companion object {
        const val TOOL_DRIVE = "listen.tool"
        fun read(value: String?): ListeningPoint? = runCatching {
            val json = JSONObject(value ?: return null)
            ListeningPoint(json.getString("id"), json.getString("title"), json.getString("occurrence"),
                json.getLong("position"), json.getString("parent"), json.getString("type"), json.getString("request"))
        }.getOrNull()

        fun preferences(context: Context, key: String) = context.getSharedPreferences(
            if (key == TOOL_DRIVE) "tool-listening" else "plex-selection", Context.MODE_PRIVATE)

        fun capture(context: Context, request: String, track: PlayableTrack, time: Long, ended: Boolean) {
            val key = if (track.id.startsWith("tooldrive:")) TOOL_DRIVE else track.listeningKey
            if (key.isEmpty()) return
            val prefs = preferences(context, key)
            if (key != TOOL_DRIVE && prefs.getString("session", null) != track.session) return
            if (prefs.getString("$key.hidden", null) == request) return
            if (ended) { prefs.edit().remove(key).apply(); return }
            if (resumeOffset(time, track.durationMs) == 0L) return
            val point = ListeningPoint(track.id, track.title, track.queueItemId, time,
                track.collectionId, track.collectionType, request)
            prefs.edit().putString(key, point.encode()).apply()
        }
    }
}

@Composable
internal fun ListeningShelf(key: String, resume: (ListeningPoint) -> Unit) {
    val context = LocalContext.current
    val prefs = remember(key) { ListeningPoint.preferences(context, key) }
    var point by remember(key) { mutableStateOf(ListeningPoint.read(prefs.getString(key, null))) }
    DisposableEffect(prefs, key) {
        val observer = SharedPreferences.OnSharedPreferenceChangeListener { store, changed ->
            if (changed == key || changed == null) point = ListeningPoint.read(store.getString(key, null))
        }
        prefs.registerOnSharedPreferenceChangeListener(observer)
        onDispose { prefs.unregisterOnSharedPreferenceChangeListener(observer) }
    }
    point?.let { item ->
        Surface(Modifier.padding(horizontal = 16.dp).fillMaxWidth(), shape = MaterialTheme.shapes.medium,
            color = MaterialTheme.colorScheme.surfaceVariant) {
            Row(verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f).clickable { resume(item) }.padding(12.dp)) {
                    Text("Continue Listening · ${formatTime(item.position)}", style = MaterialTheme.typography.labelMedium,
                        color = MaterialTheme.colorScheme.primary)
                    Text(item.title, maxLines = 1, overflow = TextOverflow.Ellipsis)
                }
                IconButton(onClick = { prefs.edit().putString("$key.hidden", item.request).remove(key).apply() }) {
                    Icon(Icons.Default.Close, "Remove from Continue Listening")
                }
            }
        }
    }
}
