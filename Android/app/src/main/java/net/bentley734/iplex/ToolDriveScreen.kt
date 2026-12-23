package net.bentley734.iplex

import androidx.compose.foundation.clickable
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.items
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.filled.PlayArrow
import androidx.compose.material.icons.filled.Search
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

@Composable
fun ToolDriveScreen(oled: Boolean, play: (List<PlayableTrack>, Int, Long) -> Unit) {
    val context = LocalContext.current
    val repository = remember { ToolDriveRepository(context.applicationContext) }
    val scope = rememberCoroutineScope()
    var shows by remember { mutableStateOf<List<ArchiveShow>>(emptyList()) }
    var loading by remember { mutableStateOf(true) }
    var query by remember { mutableStateOf("") }
    var error by remember { mutableStateOf("") }
    var selected by remember { mutableStateOf<ArchiveShow?>(null) }
    var opening by remember { mutableStateOf(false) }
    var loadAttempt by remember { mutableIntStateOf(0) }
    LaunchedEffect(loadAttempt) {
        loading = true
        error = ""
        try { shows = repository.shows().sortedByDescending { it.date } }
        catch (cancelled: CancellationException) { throw cancelled }
        catch (_: Exception) { error = "The bundled Tool Drive catalog could not be loaded." }
        finally { loading = false }
    }
    val filtered = remember(shows, query) {
        val terms = query.trim().lowercase().split(Regex("\\s+")).filter { it.isNotEmpty() }
        shows.filter { show -> terms.all { show.searchText.contains(it, ignoreCase = true) } }
    }
    Column(Modifier.fillMaxSize(), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        Text("Live recordings from the Tool Drive Project", Modifier.padding(horizontal = 18.dp), color = MaterialTheme.colorScheme.onSurfaceVariant)
        OutlinedTextField(query, { query = it }, Modifier.padding(horizontal = 16.dp).fillMaxWidth(),
            label = { Text("Search concerts") }, placeholder = { Text("Date, venue, city, or song") },
            leadingIcon = { Icon(Icons.Default.Search, null) }, singleLine = true)
        if (!loading && query.isBlank()) ListeningShelf(ListeningPoint.TOOL_DRIVE) { point ->
            if (!opening) {
                opening = true
                error = ""
                scope.launch {
                    try {
                        val ids = point.id.split(':')
                        val show = shows.first { it.id == ids[1].toLong() }
                        val source = show.sources.first { it.id == ids[2].toLong() }
                        val tracks = repository.tracks(show, source)
                        val index = point.index(tracks)
                        require(index >= 0)
                        play(tracks, index, point.position)
                    } catch (e: CancellationException) { throw e }
                    catch (_: Exception) { error = "This concert could not be resumed. Choose another recording." }
                    finally { opening = false }
                }
            }
        }
        if (loading || opening) LinearProgressIndicator(Modifier.fillMaxWidth())
        if (error.isNotEmpty()) {
            Text(error, Modifier.padding(horizontal = 18.dp), color = MaterialTheme.colorScheme.error)
            if (shows.isEmpty()) TextButton(onClick = { loadAttempt++ }, Modifier.padding(horizontal = 12.dp)) { Text("Try again") }
        }
        if (!loading) Text("${filtered.size} concerts", Modifier.padding(horizontal = 18.dp), style = MaterialTheme.typography.labelLarge)
        LazyColumn(Modifier.weight(1f), contentPadding = PaddingValues(bottom = 20.dp)) {
            items(filtered, key = { it.id }) { show ->
                ListItem(
                    headlineContent = { Text(show.date, fontWeight = FontWeight.SemiBold) },
                    supportingContent = { Column {
                        Text(show.venue, maxLines = 1, overflow = TextOverflow.Ellipsis)
                        Text(show.location, style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    } },
                    trailingContent = { Text("${show.sources.size} ${if (show.sources.size == 1) "source" else "sources"}", style = MaterialTheme.typography.labelSmall) },
                    modifier = Modifier.clickable { error = ""; selected = show },
                    colors = ListItemDefaults.colors(containerColor = if (oled) androidx.compose.ui.graphics.Color.Black else androidx.compose.ui.graphics.Color.Transparent),
                )
            }
        }
    }
    selected?.let { show ->
        AlertDialog(onDismissRequest = { if (!opening) selected = null },
            title = { Text("${show.date} · ${show.venue}") },
            text = {
                Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                    Text(show.location, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    Text("Choose a recording to stream.")
                    if (opening) LinearProgressIndicator(Modifier.fillMaxWidth())
                    if (error.isNotEmpty()) Text(error, color = MaterialTheme.colorScheme.error)
                    LazyColumn(Modifier.heightIn(max = 350.dp)) {
                        items(show.sources, key = { it.id }) { source ->
                            ListItem(headlineContent = { Text(source.version + if (source.taper.isNotBlank() && source.taper != "unknown") " · ${source.taper}" else "") },
                                supportingContent = { Text(listOf(source.recordingType, source.length, source.rating?.let { "${it}/10" }.orEmpty()).filter { it.isNotBlank() }.joinToString(" · ")) },
                                trailingContent = { Icon(Icons.Default.PlayArrow, "Play recording") },
                                modifier = Modifier.clickable(enabled = !opening) {
                                    opening = true
                                    error = ""
                                    scope.launch {
                                        try { play(repository.tracks(show, source), 0, 0L); selected = null }
                                        catch (cancelled: CancellationException) { throw cancelled }
                                        catch (_: Exception) { error = "This recording could not be streamed. Try another source or check your connection." }
                                        finally { opening = false }
                                    }
                                }, colors = ListItemDefaults.colors(containerColor = androidx.compose.ui.graphics.Color.Transparent))
                        }
                    }
                }
            }, confirmButton = { TextButton(onClick = { selected = null }, enabled = !opening) { Text("Done") } })
    }
}
