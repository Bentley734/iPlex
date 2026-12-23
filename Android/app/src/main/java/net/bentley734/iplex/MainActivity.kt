package net.bentley734.iplex

import android.Manifest
import android.content.Intent
import android.content.pm.PackageManager
import android.net.Uri
import android.os.Build
import android.os.Bundle
import androidx.activity.ComponentActivity
import androidx.activity.SystemBarStyle
import androidx.activity.compose.BackHandler
import androidx.activity.compose.setContent
import androidx.activity.enableEdgeToEdge
import androidx.activity.result.contract.ActivityResultContracts
import androidx.compose.animation.AnimatedContent
import androidx.compose.foundation.Image
import androidx.compose.foundation.background
import androidx.compose.foundation.border
import androidx.compose.foundation.clickable
import androidx.compose.foundation.horizontalScroll
import androidx.compose.foundation.layout.*
import androidx.compose.foundation.lazy.LazyColumn
import androidx.compose.foundation.lazy.grid.GridCells
import androidx.compose.foundation.lazy.grid.LazyVerticalGrid
import androidx.compose.foundation.lazy.grid.items
import androidx.compose.foundation.lazy.items
import androidx.compose.foundation.lazy.itemsIndexed
import androidx.compose.foundation.rememberScrollState
import androidx.compose.foundation.shape.RoundedCornerShape
import androidx.compose.foundation.text.KeyboardActions
import androidx.compose.foundation.text.KeyboardOptions
import androidx.compose.foundation.verticalScroll
import androidx.compose.material.icons.Icons
import androidx.compose.material.icons.automirrored.filled.ArrowBack
import androidx.compose.material.icons.filled.*
import androidx.compose.material3.*
import androidx.compose.runtime.*
import androidx.compose.ui.Alignment
import androidx.compose.ui.Modifier
import androidx.compose.ui.draw.clip
import androidx.compose.ui.graphics.Brush
import androidx.compose.ui.graphics.Color
import androidx.compose.ui.graphics.vector.ImageVector
import androidx.compose.ui.layout.ContentScale
import androidx.compose.ui.platform.LocalContext
import androidx.compose.ui.res.painterResource
import androidx.compose.ui.text.font.FontFamily
import androidx.compose.ui.text.font.FontWeight
import androidx.compose.ui.text.input.ImeAction
import androidx.compose.ui.text.input.KeyboardCapitalization
import androidx.compose.ui.text.style.TextOverflow
import androidx.compose.ui.unit.dp
import androidx.compose.ui.unit.sp
import androidx.lifecycle.compose.collectAsStateWithLifecycle
import androidx.lifecycle.viewmodel.compose.viewModel
import coil.compose.AsyncImage
import kotlinx.coroutines.delay

class MainActivity : ComponentActivity() {
    private val notificationPermission = registerForActivityResult(ActivityResultContracts.RequestPermission()) { }

    private fun requestPlaybackNotification() {
        if (Build.VERSION.SDK_INT < 33 || checkSelfPermission(Manifest.permission.POST_NOTIFICATIONS) == PackageManager.PERMISSION_GRANTED) return
        val preferences = getSharedPreferences("permissions", MODE_PRIVATE)
        if (preferences.getBoolean("notificationAsked", false)) return
        preferences.edit().putBoolean("notificationAsked", true).apply()
        notificationPermission.launch(Manifest.permission.POST_NOTIFICATIONS)
    }

    override fun onCreate(savedInstanceState: Bundle?) {
        super.onCreate(savedInstanceState)
        enableEdgeToEdge(
            statusBarStyle = SystemBarStyle.dark(android.graphics.Color.TRANSPARENT),
            navigationBarStyle = SystemBarStyle.dark(android.graphics.Color.TRANSPARENT),
        )
        setContent {
            val model: AppViewModel = viewModel()
            val appearance by model.appearance.collectAsStateWithLifecycle()
            val playback = remember { PlaybackClient(applicationContext) }
            DisposableEffect(playback) { onDispose { playback.release() } }
            IPlexTheme(appearance) {
                IPlexApp(model, playback) { requestPlaybackNotification() }
            }
        }
    }
}

private val LocalOLED = staticCompositionLocalOf { false }

@Composable
fun IPlexTheme(appearance: AppearanceSettings, content: @Composable () -> Unit) {
    fun color(value: String, fallback: Color): Color = runCatching {
        Color(android.graphics.Color.parseColor("#$value"))
    }.getOrDefault(fallback)
    val accent = color(appearance.accent, Color(0xFFABE3FF))
    val text = color(appearance.text, Color(0xFFF2F7FF))
    CompositionLocalProvider(LocalOLED provides appearance.oled, LocalContentColor provides text) {
        MaterialTheme(colorScheme = darkColorScheme(
            primary = accent, onPrimary = Color(0xFF06121C), secondary = accent,
            primaryContainer = if (appearance.oled) Color(0xFF1C2025) else Color(0xFF1D3F52),
            onPrimaryContainer = text,
            secondaryContainer = if (appearance.oled) Color(0xFF20252B) else Color(0xFF244058),
            onSecondaryContainer = text,
            background = if (appearance.oled) Color.Black else Color(0xFF0A1427),
            surface = if (appearance.oled) Color(0xFF090A0C) else Color(0xFF14223A),
            surfaceVariant = if (appearance.oled) Color(0xFF121316) else Color(0xFF20324C),
            surfaceContainerLowest = if (appearance.oled) Color.Black else Color(0xFF091120),
            surfaceContainerLow = if (appearance.oled) Color(0xFF060708) else Color(0xFF111D31),
            surfaceContainer = if (appearance.oled) Color(0xFF090A0C) else Color(0xFF14223A),
            surfaceContainerHigh = if (appearance.oled) Color(0xFF101113) else Color(0xFF1B2B43),
            surfaceContainerHighest = if (appearance.oled) Color(0xFF17181B) else Color(0xFF22334C),
            surfaceDim = if (appearance.oled) Color.Black else Color(0xFF0A1427),
            surfaceBright = if (appearance.oled) Color(0xFF1C1D20) else Color(0xFF2C405B),
            surfaceTint = if (appearance.oled) Color.Transparent else accent,
            onBackground = text, onSurface = text, onSurfaceVariant = text.copy(alpha = .72f),
            outline = Color.White.copy(alpha = .18f),
        ), content = content)
    }
}

private enum class Destination(val title: String, val icon: ImageVector) {
    Library("Library", Icons.Default.LibraryMusic),
    ToolDrive("Tool Drive", Icons.Default.Folder),
    Settings("Settings", Icons.Default.Settings),
    Downloads("Downloads", Icons.Default.Download),
    Stream("iStream", Icons.Default.LiveTv),
}

@OptIn(ExperimentalMaterial3Api::class)
@Composable
private fun IPlexApp(model: AppViewModel, playback: PlaybackClient, requestNotification: () -> Unit) {
    val state by model.state.collectAsStateWithLifecycle()
    val appearance by model.appearance.collectAsStateWithLifecycle()
    val player by playback.state.collectAsStateWithLifecycle()
    val context = LocalContext.current
    var destination by rememberSaveableDestination()
    var nowPlaying by remember { mutableStateOf(false) }
    var video by remember { mutableStateOf<LibraryItem?>(null) }

    fun play(item: LibraryItem) {
        model.preparePlayback(item) { tracks, index ->
            if (tracks[index].video) VideoActivity.launch(context, tracks[index], appearance.oled)
            else { requestNotification(); playback.play(tracks, index) }
        }
    }

    BackHandler(enabled = nowPlaying || destination != Destination.Library || state.path.isNotEmpty()) {
        when {
            nowPlaying -> nowPlaying = false
            destination == Destination.Stream && model.stream.selected != null -> model.stream.close()
            destination != Destination.Library -> destination = Destination.Library
            else -> model.back()
        }
    }
    BoxWithConstraints(Modifier.fillMaxSize().background(
        if (appearance.oled) Brush.linearGradient(listOf(Color.Black, Color.Black))
        else Brush.linearGradient(listOf(Color(0xFF101C38), Color(0xFF083C50), Color(0xFF100C25))),
    )) {
        val tablet = maxWidth >= 700.dp
        Row(Modifier.fillMaxSize()) {
            if (tablet) NavigationRail(
                modifier = Modifier.fillMaxHeight().windowInsetsPadding(WindowInsets.statusBars),
                containerColor = MaterialTheme.colorScheme.surface.copy(alpha = .75f),
                header = { Image(painterResource(R.drawable.prismatic_note_dark), "iPlex", Modifier.padding(12.dp).size(48.dp)) },
            ) {
                Spacer(Modifier.height(24.dp))
                Destination.entries.forEach { entry ->
                    NavigationRailItem(selected = destination == entry, onClick = { destination = entry },
                        icon = { Icon(entry.icon, null) }, label = { Text(entry.title) })
                }
            }
            Scaffold(
                containerColor = Color.Transparent,
                topBar = {
                    TopAppBar(title = {
                        Row(verticalAlignment = Alignment.CenterVertically, horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                            if (!tablet) Image(painterResource(R.drawable.prismatic_note_dark), null, Modifier.size(34.dp))
                            Text(if (destination == Destination.Library) state.path.lastOrNull()?.title ?: "iPlex" else destination.title,
                                maxLines = 1, overflow = TextOverflow.Ellipsis, fontWeight = FontWeight.SemiBold)
                        }
                    }, navigationIcon = {
                        if (destination == Destination.Library && state.path.isNotEmpty()) IconButton(onClick = { model.back() }) {
                            Icon(Icons.AutoMirrored.Filled.ArrowBack, "Back")
                        }
                    }, actions = {
                        if (destination == Destination.Library && state.account) IconButton(onClick = {
                            if (state.server == null) model.refreshServers() else model.loadPage()
                        }, enabled = !state.loading) { Icon(Icons.Default.Refresh, "Refresh library") }
                    }, colors = TopAppBarDefaults.topAppBarColors(containerColor = Color.Transparent))
                },
                bottomBar = {
                    Column {
                        if (player.title.isNotEmpty()) PlayerBar(player, playback) { nowPlaying = true }
                        if (!tablet) NavigationBar(containerColor = MaterialTheme.colorScheme.surface.copy(alpha = .96f)) {
                            Destination.entries.forEach { entry ->
                                NavigationBarItem(selected = destination == entry, onClick = { destination = entry },
                                    icon = { Icon(entry.icon, null) }, label = { Text(entry.title) })
                            }
                        }
                    }
                },
            ) { padding ->
                Box(Modifier.padding(padding).fillMaxSize()) {
                    when (destination) {
                        Destination.Library -> LibraryScreen(state, model, { item ->
                            when (item.type) {
                                "track" -> play(item)
                                "movie", "episode" -> video = item
                                else -> model.open(item)
                            }
                        }, ::play, { destination = Destination.Settings }) { point ->
                            model.resumeMusic(point) { tracks, index, position ->
                                requestNotification(); playback.play(tracks, index, position)
                            }
                        }
                        Destination.ToolDrive -> ToolDriveScreen(appearance.oled) { tracks, index, position ->
                            requestNotification(); playback.play(tracks, index, position)
                        }
                        Destination.Downloads -> DownloadsScreen(model.stream, appearance.oled)
                        Destination.Stream -> StreamScreen(model.stream, state.server?.name, appearance.oled) {
                            destination = Destination.Downloads
                        }
                        Destination.Settings -> SettingsScreen(state, appearance, model) {
                            playback.stop(); model.disconnect()
                        }
                    }
                }
            }
        }
    }
    if (nowPlaying) NowPlayingDialog(player, playback, onDismiss = { nowPlaying = false })
    video?.let { item ->
        AlertDialog(onDismissRequest = { video = null }, title = { Text(item.title) },
            text = { Column(verticalArrangement = Arrangement.spacedBy(12.dp)) {
                if (item.thumb.isNotEmpty()) AsyncImage(item.thumb, null, Modifier.fillMaxWidth().heightIn(max = 220.dp).clip(RoundedCornerShape(16.dp)), contentScale = ContentScale.Crop)
                if (item.subtitle.isNotEmpty()) Text(item.subtitle, color = MaterialTheme.colorScheme.primary)
                Text(item.summary.ifEmpty { "Play this title from your Plex library." }, maxLines = 10, overflow = TextOverflow.Ellipsis)
            } }, confirmButton = { TextButton(onClick = { video = null; play(item) }) { Text(if (item.resumeMs > 0) "Resume · ${formatTime(item.resumeMs)}" else "Play") } },
            dismissButton = { TextButton(onClick = { video = null }) { Text("Close") } })
    }
}

@Composable
private fun rememberSaveableDestination(): MutableState<Destination> = androidx.compose.runtime.saveable.rememberSaveable { mutableStateOf(Destination.Library) }

@Composable
private fun GlassPanel(modifier: Modifier = Modifier, content: @Composable ColumnScope.() -> Unit) {
    Column(modifier.clip(RoundedCornerShape(24.dp))
        .background(MaterialTheme.colorScheme.surface.copy(alpha = if (LocalOLED.current) .98f else .80f))
        .border(1.dp, Color.White.copy(alpha = .12f), RoundedCornerShape(24.dp)).padding(20.dp),
        verticalArrangement = Arrangement.spacedBy(14.dp), content = content)
}

@Composable
private fun LibraryScreen(state: LibraryState, model: AppViewModel, open: (LibraryItem) -> Unit,
                          play: (LibraryItem) -> Unit, settings: () -> Unit, resume: (ListeningPoint) -> Unit) {
    if (!state.account) {
        LinkScreen(state, model)
        return
    }
    Column(Modifier.fillMaxSize(), verticalArrangement = Arrangement.spacedBy(10.dp)) {
        if (state.error.isNotEmpty()) ErrorMessage(state.error, Modifier.padding(horizontal = 16.dp))
        if (state.server == null) {
            Column(Modifier.padding(24.dp), verticalArrangement = Arrangement.spacedBy(16.dp)) {
                Text(if (state.loading) "Finding your Plex servers…" else "Choose a Plex server", style = MaterialTheme.typography.headlineSmall)
                if (state.loading) LinearProgressIndicator(Modifier.fillMaxWidth())
                state.servers.forEach { server -> OutlinedButton(onClick = { model.selectServer(server) }, Modifier.fillMaxWidth()) { Text(server.name) } }
                if (state.servers.isEmpty() && !state.loading) {
                    Text("No accessible Plex Media Servers were found. Check that your server is running and shared with this Plex account.")
                    Button(onClick = model::refreshServers) { Text("Try again") }
                }
            }
            return
        }
        if (state.path.isEmpty()) {
            Row(Modifier.padding(horizontal = 16.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                ChoiceMenu(state.library?.title ?: "Choose a library", state.libraries.map { it.title }, Modifier.weight(1f)) { model.selectLibrary(state.libraries[it]) }
                IconButton(onClick = settings) { Icon(Icons.Default.Dns, "Choose server in Settings") }
            }
            if (state.library?.type == "artist") Row(Modifier.horizontalScroll(rememberScrollState()).padding(horizontal = 16.dp), horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                listOf("album" to "Albums", "artist" to "Artists", "track" to "Tracks", "playlist" to "Playlists").forEach { (kind, title) ->
                    FilterChip(selected = state.kind == kind, onClick = { model.selectKind(kind) }, label = { Text(title) })
                }
            }
            if (state.query.isBlank() && state.library?.type == "artist")
                ListeningShelf("listen.${state.server.id}.${state.library.id}", resume)
            if (state.query.isBlank() && state.watching.isNotEmpty()) {
                Text("Continue Watching", Modifier.padding(horizontal = 16.dp), style = MaterialTheme.typography.titleMedium)
                androidx.compose.foundation.lazy.LazyRow(contentPadding = PaddingValues(horizontal = 16.dp),
                    horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                    items(state.watching, key = { it.id }) { row ->
                        Surface(shape = RoundedCornerShape(16.dp), color = MaterialTheme.colorScheme.surfaceVariant) {
                            Row(verticalAlignment = Alignment.CenterVertically) {
                                Column(Modifier.width(196.dp).clickable { play(row) }.padding(12.dp)) {
                                    Text(row.title, maxLines = 1, overflow = TextOverflow.Ellipsis)
                                    Text("Resume · ${formatTime(row.resumeMs)}", style = MaterialTheme.typography.labelMedium)
                                }
                                IconButton(onClick = { model.dismiss(row) }) {
                                    Icon(Icons.Default.Close, "Remove ${row.title} from Continue Watching")
                                }
                            }
                        }
                    }
                }
            }
            var query by remember(state.kind, state.library?.id, state.query) { mutableStateOf(state.query) }
            OutlinedTextField(query, { query = it }, Modifier.padding(horizontal = 16.dp).fillMaxWidth(),
                placeholder = { Text("Search ${state.library?.title ?: "library"}") }, singleLine = true,
                leadingIcon = { Icon(Icons.Default.Search, null) },
                trailingIcon = { if (query.isNotEmpty()) IconButton(onClick = { query = ""; model.search("") }) { Icon(Icons.Default.Close, "Clear search") } },
                keyboardOptions = KeyboardOptions(imeAction = ImeAction.Search),
                keyboardActions = KeyboardActions(onSearch = { model.search(query) }), shape = RoundedCornerShape(18.dp))
        } else {
            val parent = state.path.last()
            Row(Modifier.padding(horizontal = 18.dp), verticalAlignment = Alignment.CenterVertically) {
                Column(Modifier.weight(1f)) {
                    if (parent.subtitle.isNotEmpty()) Text(parent.subtitle, color = MaterialTheme.colorScheme.onSurfaceVariant)
                    if (parent.summary.isNotEmpty()) Text(parent.summary, maxLines = 2, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodySmall)
                }
                if (parent.type in listOf("album", "playlist")) FilledTonalButton(onClick = { play(parent) }, enabled = !state.loading) {
                    Icon(Icons.Default.PlayArrow, null); Text("Play all")
                }
            }
        }
        if (state.loading) LinearProgressIndicator(Modifier.fillMaxWidth())
        if (state.library == null) {
            Text("This server has no music, movie, or TV libraries available to this account.", Modifier.padding(24.dp))
        } else if (state.items.isEmpty() && !state.loading) {
            Box(Modifier.fillMaxSize().padding(24.dp), contentAlignment = Alignment.Center) { Text(if (state.query.isNotEmpty()) "No matching titles." else "No titles were found in this library.") }
        } else if (state.kind == "track" || state.items.firstOrNull()?.type in listOf("track", "episode")) {
            LazyColumn(Modifier.weight(1f), contentPadding = PaddingValues(bottom = 20.dp)) {
                itemsIndexed(state.items, key = { index, item -> "${item.type}:${item.id}:$index" }) { _, item ->
                    ListItem(headlineContent = { Text(item.title, maxLines = 2, overflow = TextOverflow.Ellipsis) },
                        supportingContent = { Text(item.subtitle.ifEmpty { formatTime(item.durationMs) }, maxLines = 1) },
                        leadingContent = { if (item.thumb.isNotEmpty()) Artwork(item.thumb, Modifier.size(50.dp)) else Icon(Icons.Default.MusicNote, null) },
                        trailingContent = { Icon(Icons.Default.PlayArrow, "Play") },
                        modifier = Modifier.clickable { open(item) }, colors = ListItemDefaults.colors(containerColor = Color.Transparent))
                }
                if (state.hasMore) item { MoreButton(state.loading) { model.loadPage(true) } }
            }
        } else {
            LazyVerticalGrid(columns = GridCells.Adaptive(145.dp), modifier = Modifier.weight(1f),
                contentPadding = PaddingValues(16.dp), verticalArrangement = Arrangement.spacedBy(18.dp), horizontalArrangement = Arrangement.spacedBy(14.dp)) {
                items(state.items, key = { "${it.type}:${it.id}" }) { item ->
                    Column(Modifier.clip(RoundedCornerShape(16.dp)).clickable { open(item) }, verticalArrangement = Arrangement.spacedBy(8.dp)) {
                        Artwork(item.thumb, Modifier.fillMaxWidth().aspectRatio(if (item.type in listOf("movie", "show", "season")) 2f / 3f else 1f))
                        Text(item.title, fontWeight = FontWeight.Medium, maxLines = 2, overflow = TextOverflow.Ellipsis)
                        if (item.subtitle.isNotEmpty()) Text(item.subtitle, color = MaterialTheme.colorScheme.onSurfaceVariant, style = MaterialTheme.typography.bodySmall, maxLines = 1, overflow = TextOverflow.Ellipsis)
                    }
                }
                if (state.hasMore) item(span = { androidx.compose.foundation.lazy.grid.GridItemSpan(maxLineSpan) }) { MoreButton(state.loading) { model.loadPage(true) } }
            }
        }
    }
}

@Composable
private fun LinkScreen(state: LibraryState, model: AppViewModel) {
    val context = LocalContext.current
    Box(Modifier.fillMaxSize().padding(24.dp).verticalScroll(rememberScrollState()), contentAlignment = Alignment.Center) {
        GlassPanel(Modifier.widthIn(max = 480.dp)) {
            Image(painterResource(R.drawable.prismatic_note_dark), null, Modifier.size(86.dp).align(Alignment.CenterHorizontally))
            Text("Your library. Every screen.", style = MaterialTheme.typography.headlineSmall, fontWeight = FontWeight.SemiBold)
            Text("Connect your Plex account to browse music, movies, and TV on iPlex.", color = MaterialTheme.colorScheme.onSurfaceVariant)
            if (state.pin != null) {
                val pin = state.pin
                var remaining by remember(pin.id) { mutableIntStateOf(pin.expiresIn) }
                LaunchedEffect(pin.id) {
                    while (remaining > 0) { remaining = ((pin.createdAtMs + pin.expiresIn * 1000L - System.currentTimeMillis()) / 1000).toInt().coerceAtLeast(0); delay(1000) }
                }
                Text("Go to plex.tv/link and enter this code:")
                Text(pin.code, Modifier.align(Alignment.CenterHorizontally), fontFamily = FontFamily.Monospace,
                    fontSize = 44.sp, letterSpacing = 7.sp, color = MaterialTheme.colorScheme.primary, fontWeight = FontWeight.Bold)
                Text("Waiting for approval · ${formatTime(remaining * 1000L)}", Modifier.align(Alignment.CenterHorizontally), style = MaterialTheme.typography.bodySmall)
                Button(onClick = { context.startActivity(Intent(Intent.ACTION_VIEW, Uri.parse("https://plex.tv/link"))) }, Modifier.fillMaxWidth()) { Text("Open plex.tv/link") }
            } else if (state.linking) {
                CircularProgressIndicator(Modifier.align(Alignment.CenterHorizontally))
            }
            if (state.error.isNotEmpty()) ErrorMessage(state.error)
            if (state.linking) TextButton(onClick = model::cancelLink, Modifier.align(Alignment.CenterHorizontally)) { Text("Cancel") }
            else Button(onClick = model::beginLink, Modifier.fillMaxWidth()) { Text("Connect Plex") }
        }
    }
}

@Composable
private fun SettingsScreen(state: LibraryState, appearance: AppearanceSettings, model: AppViewModel, disconnect: () -> Unit) {
    var text by remember(appearance.text) { mutableStateOf(appearance.text) }
    var accent by remember(appearance.accent) { mutableStateOf(appearance.accent) }
    var confirmDisconnect by remember { mutableStateOf(false) }
    Column(Modifier.fillMaxSize().verticalScroll(rememberScrollState()).padding(20.dp), verticalArrangement = Arrangement.spacedBy(18.dp)) {
        GlassPanel(Modifier.fillMaxWidth()) {
            Text("Liquid Glass", style = MaterialTheme.typography.titleLarge)
            Text("Theme", fontWeight = FontWeight.SemiBold)
            Row(horizontalArrangement = Arrangement.spacedBy(8.dp)) {
                FilterChip(!appearance.oled, { model.setAppearance(appearance.copy(oled = false)) }, label = { Text("Liquid Glass") })
                FilterChip(appearance.oled, { model.setAppearance(appearance.copy(oled = true)) }, label = { Text("OLED") })
            }
            Text(if (appearance.oled) "Pure black backgrounds, darker glass, and subtle edges." else "Soft color, translucent surfaces, and glass edges.", color = MaterialTheme.colorScheme.onSurfaceVariant)
            OutlinedTextField(text, { text = it.removePrefix("#").take(6) }, label = { Text("Text color · hex") }, singleLine = true, modifier = Modifier.fillMaxWidth(), keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Characters))
            OutlinedTextField(accent, { accent = it.removePrefix("#").take(6) }, label = { Text("Accent color · hex") }, singleLine = true, modifier = Modifier.fillMaxWidth(), keyboardOptions = KeyboardOptions(capitalization = KeyboardCapitalization.Characters))
            Row(horizontalArrangement = Arrangement.spacedBy(10.dp)) {
                Button(onClick = { model.setAppearance(appearance.copy(text = text.uppercase(), accent = accent.uppercase())) }, enabled = text.matches(Regex("[0-9A-Fa-f]{6}")) && accent.matches(Regex("[0-9A-Fa-f]{6}"))) { Text("Apply colors") }
                TextButton(onClick = { model.setAppearance(appearance.copy(text = "F2F7FF", accent = "ABE3FF")) }) { Text("Reset") }
            }
        }
        GlassPanel(Modifier.fillMaxWidth()) {
            Text("Plex Connection", style = MaterialTheme.typography.titleLarge)
            if (state.account) {
                Text(state.server?.name ?: "Choose your Plex server.")
                ChoiceMenu(state.server?.name ?: "Choose a server", state.servers.map { it.name }, Modifier.fillMaxWidth()) { model.selectServer(state.servers[it]) }
                if (state.loading) LinearProgressIndicator(Modifier.fillMaxWidth())
                if (state.error.isNotEmpty()) ErrorMessage(state.error)
                Row {
                    TextButton(onClick = model::refreshServers, enabled = !state.loading) { Text("Refresh servers") }
                    TextButton(onClick = { confirmDisconnect = true }) { Text("Disconnect") }
                }
            } else Text("Use Connect Plex in the Library tab to link your account with plex.tv/link.")
        }
        GlassPanel(Modifier.fillMaxWidth()) {
            Text("iPlex for Android", style = MaterialTheme.typography.titleLarge)
            Text("${BuildConfig.VERSION_NAME} · Phones and tablets")
            Text("An independent player for your Plex libraries.", color = MaterialTheme.colorScheme.onSurfaceVariant)
        }
    }
    if (confirmDisconnect) AlertDialog(onDismissRequest = { confirmDisconnect = false }, title = { Text("Disconnect Plex?") },
        text = { Text("This removes the Plex credentials saved on this device and stops playback.") },
        confirmButton = { TextButton(onClick = { confirmDisconnect = false; disconnect() }) { Text("Disconnect") } },
        dismissButton = { TextButton(onClick = { confirmDisconnect = false }) { Text("Cancel") } })
}

@Composable
private fun ChoiceMenu(title: String, choices: List<String>, modifier: Modifier = Modifier, select: (Int) -> Unit) {
    var expanded by remember { mutableStateOf(false) }
    Box(modifier) {
        OutlinedButton(onClick = { expanded = true }, Modifier.fillMaxWidth(), enabled = choices.isNotEmpty()) {
            Text(title, Modifier.weight(1f), maxLines = 1, overflow = TextOverflow.Ellipsis)
            Icon(Icons.Default.ArrowDropDown, null)
        }
        DropdownMenu(expanded, { expanded = false }) { choices.forEachIndexed { index, value -> DropdownMenuItem(text = { Text(value) }, onClick = { expanded = false; select(index) }) } }
    }
}

@Composable
internal fun Artwork(url: String, modifier: Modifier = Modifier) {
    Box(modifier.clip(RoundedCornerShape(16.dp)).background(MaterialTheme.colorScheme.surfaceVariant), contentAlignment = Alignment.Center) {
        Icon(Icons.Default.MusicNote, null, Modifier.size(36.dp), tint = MaterialTheme.colorScheme.primary.copy(alpha = .45f))
        if (url.isNotEmpty()) AsyncImage(url, null, Modifier.fillMaxSize(), contentScale = ContentScale.Crop)
    }
}

@Composable
private fun MoreButton(loading: Boolean, click: () -> Unit) {
    Box(Modifier.fillMaxWidth().padding(16.dp), contentAlignment = Alignment.Center) { OutlinedButton(click, enabled = !loading) { Text("Load more") } }
}

@Composable
private fun ErrorMessage(text: String, modifier: Modifier = Modifier) {
    Surface(modifier.fillMaxWidth(), color = MaterialTheme.colorScheme.errorContainer, shape = RoundedCornerShape(16.dp)) {
        Text(text, Modifier.padding(16.dp), color = MaterialTheme.colorScheme.onErrorContainer, style = MaterialTheme.typography.bodyMedium)
    }
}

@Composable
private fun PlayerBar(state: PlaybackState, player: PlaybackClient, open: () -> Unit) {
    Surface(color = MaterialTheme.colorScheme.surface, tonalElevation = 0.dp) {
        Column {
            LinearProgressIndicator(progress = { if (state.durationMs > 0) (state.positionMs.toFloat() / state.durationMs).coerceIn(0f, 1f) else 0f }, Modifier.fillMaxWidth().height(2.dp))
            Row(Modifier.fillMaxWidth().clickable(onClick = open).padding(horizontal = 12.dp, vertical = 8.dp), verticalAlignment = Alignment.CenterVertically) {
                Artwork(state.artwork, Modifier.size(48.dp))
                Column(Modifier.weight(1f).padding(horizontal = 12.dp)) {
                    Text(state.title, maxLines = 1, overflow = TextOverflow.Ellipsis, fontWeight = FontWeight.Medium)
                    Text(state.artist, maxLines = 1, overflow = TextOverflow.Ellipsis, style = MaterialTheme.typography.bodySmall, color = MaterialTheme.colorScheme.onSurfaceVariant)
                }
                IconButton(onClick = player::toggle) { if (state.buffering) CircularProgressIndicator(Modifier.size(22.dp), strokeWidth = 2.dp) else Icon(if (state.playing) Icons.Default.Pause else Icons.Default.PlayArrow, if (state.playing) "Pause" else "Play") }
                IconButton(onClick = player::next, enabled = state.canNext) { Icon(Icons.Default.SkipNext, "Next") }
            }
        }
    }
}

@Composable
private fun NowPlayingDialog(state: PlaybackState, player: PlaybackClient, onDismiss: () -> Unit) {
    var seek by remember { mutableStateOf<Float?>(null) }
    AlertDialog(onDismissRequest = onDismiss, title = { Text("Now Playing") },
        text = {
            Column(verticalArrangement = Arrangement.spacedBy(14.dp)) {
                Artwork(state.artwork, Modifier.fillMaxWidth().aspectRatio(1f))
                Text(state.title, style = MaterialTheme.typography.titleLarge, maxLines = 3)
                Text(state.artist, color = MaterialTheme.colorScheme.onSurfaceVariant)
                Slider(value = seek ?: state.positionMs.toFloat().coerceIn(0f, state.durationMs.toFloat().coerceAtLeast(1f)),
                    onValueChange = { seek = it }, valueRange = 0f..state.durationMs.toFloat().coerceAtLeast(1f),
                    onValueChangeFinished = { seek?.let { player.seekTo(it.toLong()) }; seek = null }, enabled = state.durationMs > 0)
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.SpaceBetween) { Text(formatTime(state.positionMs)); Text(formatTime(state.durationMs)) }
                Row(Modifier.fillMaxWidth(), horizontalArrangement = Arrangement.Center) {
                    IconButton(player::previous, enabled = state.canPrevious) { Icon(Icons.Default.SkipPrevious, "Previous") }
                    FilledIconButton(player::toggle, Modifier.size(60.dp)) { Icon(if (state.playing) Icons.Default.Pause else Icons.Default.PlayArrow, if (state.playing) "Pause" else "Play", Modifier.size(32.dp)) }
                    IconButton(player::next, enabled = state.canNext) { Icon(Icons.Default.SkipNext, "Next") }
                }
                if (state.error.isNotEmpty()) ErrorMessage(state.error)
            }
        }, confirmButton = { TextButton(onDismiss) { Text("Done") } },
        dismissButton = { TextButton(onClick = { player.stop(); onDismiss() }) { Text("Stop") } })
}

internal fun formatTime(ms: Long): String {
    val seconds = ms.coerceAtLeast(0) / 1000
    return if (seconds >= 3600) "%d:%02d:%02d".format(seconds / 3600, seconds / 60 % 60, seconds % 60)
        else "%d:%02d".format(seconds / 60, seconds % 60)
}
