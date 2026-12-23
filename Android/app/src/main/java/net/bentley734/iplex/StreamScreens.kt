package net.bentley734.iplex

import androidx.activity.compose.BackHandler
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import kotlinx.coroutines.CancellationException
import kotlinx.coroutines.launch

@Composable
internal fun StreamScreen(model: StreamModel, server: String?, oled: Boolean, downloads: () -> Unit) {
    var settings by remember { mutableStateOf(false) }
    val selected = model.selected
    if (settings) AddonDialog(model) { settings = false }
    if (selected != null) {
        BackHandler { model.close() }
        StreamDetails(model, selected, oled, downloads)
        return
    }
    LaunchedEffect(model) {
        if (model.category != "Watchlist" && model.titles.isEmpty() && !model.loading && model.issue.isEmpty())
            model.browse(model.category, model.query)
    }
    Column(Modifier.fillMaxSize().padding(horizontal = 14.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        Row(verticalAlignment = Alignment.CenterVertically) {
            Text(server?.let { "Plex first · $it" } ?: "Connect Plex in Library to include your videos",
                Modifier.weight(1f), style = MaterialTheme.typography.bodySmall, maxLines = 2)
            TextButton(onClick = { settings = true }) { Text("Add-on") }
        }
        Row(Modifier.horizontalScroll(rememberScrollState()), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
            listOf("Movies", "TV", "Anime", "Watchlist").forEach { category ->
                FilterChip(model.category == category, { model.browse(category) }, label = { Text(category) })
            }
        }
        val saved = model.category == "Watchlist"
        var search by remember(model.query, model.category) { mutableStateOf(model.query) }
        if (!saved) OutlinedTextField(search, { search = it.take(120) }, modifier = Modifier.fillMaxWidth(),
            placeholder = { Text("Search ${model.category}") }, singleLine = true,
            trailingIcon = { IconButton(onClick = { model.browse(model.category, search) }) {
                Icon(Icons.Default.Search, "Search iStream")
            } }, keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
            keyboardActions = KeyboardActions(onSearch = { model.browse(model.category, search) }))
        val rows = if (saved) model.watchlist else model.titles
        when {
            model.loading -> LinearProgressIndicator(Modifier.fillMaxWidth())
            model.issue.isNotEmpty() -> Text(model.issue, color = MaterialTheme.colorScheme.error)
            rows.isEmpty() -> Text(if (saved) "Save movies and shows here with Add to watchlist." else "No matching titles.")
            else -> LazyVerticalGrid(GridCells.Adaptive(140.dp), modifier = Modifier.weight(1f),
                horizontalArrangement = Arrangement.spacedBy(12.dp), verticalArrangement = Arrangement.spacedBy(14.dp)) {
                items(rows, key = { it.key }) { title ->
                    Column(Modifier.clickable { model.open(title) }, verticalArrangement = Arrangement.spacedBy(5.dp)) {
                        if (title.poster.isNotEmpty()) Artwork(title.poster, Modifier.fillMaxWidth().aspectRatio(2f / 3f))
                        Text(title.name, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        Text(listOf(if (title.anime) "Anime" else if (title.series) "TV" else "Movie",
                            title.year.takeIf { it > 0 }?.toString().orEmpty()).filter(String::isNotEmpty).joinToString(" · "),
                            style = MaterialTheme.typography.labelSmall, color = MaterialTheme.colorScheme.primary)
                    }
                }
            }
        }
    }
}

@Composable
private fun AddonDialog(model: StreamModel, close: () -> Unit) {
    var address by remember { mutableStateOf("") }
    var busy by remember { mutableStateOf(false) }
    var failed by remember { mutableStateOf(false) }
    val scope = rememberCoroutineScope()
    AlertDialog(onDismissRequest = close, title = { Text("HTTPS stream add-on") },
        text = { Column(verticalArrangement = Arrangement.spacedBy(8.dp)) {
            Text("Use a trusted manifest for this session. The add-on receives title and episode IDs. Only direct HTTPS links play.")
            if (model.addon.isNotEmpty()) TextButton(onClick = { model.addon = ""; close() }) { Text("Remove current add-on") }
            OutlinedTextField(address, { address = it.take(2048) }, label = { Text("https://…/manifest.json") }, singleLine = true)
            if (busy) LinearProgressIndicator()
            if (failed) Text("Couldn’t verify a stream manifest at this address.", color = MaterialTheme.colorScheme.error)
        } },
        confirmButton = { TextButton(enabled = !busy && address.isNotBlank(), onClick = {
            busy = true
            scope.launch {
                try { model.addon = StreamCatalog.validateAddon(address); close() }
                catch (e: CancellationException) { throw e }
                catch (_: Exception) { failed = true }
                finally { busy = false }
            }
        }) { Text("Connect") } },
        dismissButton = { TextButton(onClick = close) { Text("Cancel") } })
}

@Composable
private fun StreamDetails(model: StreamModel, title: StreamTitle, oled: Boolean, downloads: () -> Unit) {
    val context = LocalContext.current
    var picker by remember { mutableStateOf(false) }
    if (picker) AlertDialog(onDismissRequest = { picker = false }, title = { Text("Episodes") }, text = {
        LazyColumn(Modifier.heightIn(max = 420.dp)) {
            items(model.episodes) { item ->
                ListItem(headlineContent = { Text(item.label) }, modifier = Modifier.clickable {
                    picker = false
                    model.lookup(title, item)
                })
            }
        }
    }, confirmButton = { TextButton(onClick = { picker = false }) { Text("Done") } })
    LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(16.dp), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        item {
            Row(verticalAlignment = Alignment.CenterVertically) {
                IconButton(onClick = model::close) { Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back to iStream") }
                Text(title.name, style = MaterialTheme.typography.titleLarge)
            }
            if (title.summary.isNotBlank()) Text(title.summary, maxLines = 5, overflow = TextOverflow.Ellipsis)
            TextButton(onClick = { model.toggle(title) }) {
                Text(if (model.watchlist.any { it.key == title.key }) "Remove from watchlist" else "Add to watchlist")
            }
            if (model.episodes.isNotEmpty()) OutlinedButton(onClick = { picker = true }, Modifier.fillMaxWidth()) {
                Text(model.episode?.label ?: "Choose episode", Modifier.weight(1f), maxLines = 2)
                Icon(Icons.Default.ArrowDropDown, null)
            }
            Text("Playback sources", style = MaterialTheme.typography.titleMedium)
            if (model.looking) LinearProgressIndicator(Modifier.fillMaxWidth())
            if (model.sourceIssue.isNotEmpty()) Text(model.sourceIssue)
        }
        items(model.sources) { source ->
            val track = source.track
            ListItem(headlineContent = { Text(source.label, maxLines = 3, overflow = TextOverflow.Ellipsis) },
                supportingContent = { Text(if (track.resumeMs > 0) "Resume · ${formatTime(track.resumeMs)}" else "Play") },
                leadingContent = { Icon(Icons.Default.PlayArrow, null) },
                trailingContent = {
                    if (VideoFiles.canSave(track)) IconButton(enabled = model.downloading.isEmpty(), onClick = {
                        model.save(track)
                        downloads()
                    }) { Icon(Icons.Default.Download, "Save to Downloads") }
                }, modifier = Modifier.clickable { VideoActivity.launch(context, track.copy(eagerBuffer = true), oled) })
        }
    }
}

@Composable
internal fun DownloadsScreen(model: StreamModel, oled: Boolean) {
    val context = LocalContext.current
    var removing by remember { mutableStateOf<OfflineVideo?>(null) }
    removing?.let { entry ->
        AlertDialog(onDismissRequest = { removing = null }, title = { Text("Remove download?") },
            text = { Text(entry.title) }, confirmButton = {
                TextButton(onClick = { model.delete(entry); removing = null }) { Text("Remove") }
            }, dismissButton = { TextButton(onClick = { removing = null }) { Text("Cancel") } })
    }
    LazyColumn(Modifier.fillMaxSize(), contentPadding = PaddingValues(16.dp), verticalArrangement = Arrangement.spacedBy(8.dp)) {
        if (model.downloading.isNotEmpty()) item {
            Text("Saving ${model.downloading}")
            LinearProgressIndicator(Modifier.fillMaxWidth())
            TextButton(onClick = model::cancelDownload) { Text("Cancel download") }
        }
        if (model.downloadIssue.isNotEmpty()) item { Text(model.downloadIssue, color = MaterialTheme.colorScheme.error) }
        if (model.downloads.isEmpty() && model.downloading.isEmpty()) item {
            Text("No downloads yet", style = MaterialTheme.typography.titleLarge)
            Text("Use the download button beside an eligible iStream video to watch it offline.")
        }
        items(model.downloads, key = { it.id }) { entry ->
            ListItem(headlineContent = { Text(entry.title) }, leadingContent = { Icon(Icons.Default.PlayArrow, null) },
                trailingContent = { IconButton(onClick = { removing = entry }) { Icon(Icons.Default.Delete, "Remove download") } },
                modifier = Modifier.clickable { VideoActivity.launch(context, entry.track(), oled) })
        }
    }
}
