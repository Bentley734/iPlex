using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace IStream.Windows
{
    internal interface ILinkedPlex
    {
        Task<Title[]> Browse(string type, string query, int offset, CancellationToken ct);
        Task<Title> Details(Title title, CancellationToken ct);
        Task<byte[]> Poster(Title title, CancellationToken ct);
        Task<PlaybackSource[]> LinkedPlexStreams(Title title, Episode episode, CancellationToken ct);
    }

    internal sealed class StreamPanel : UserControl
    {
        enum Screen { Movies, Television, Anime, Watchlist, History, Downloads, Details }
        readonly LocalLibrary library;
        readonly Network network;
        readonly Catalog catalog;
        readonly AnimeCatalog anime;
        readonly ILinkedPlex plex;
        internal Action OpenPlexSettings { get; set; }
        internal string ServerName { get; set; }
        bool changingSources, pickedSource;
        CancellationTokenSource buffering;
        internal void ShowBuffering(CancellationTokenSource cancellation)
        {
            buffering = cancellation;
            if (IsDisposed) return;
            status.Text = cancellation == null ? "" : "Buffering video…";
            if (streamPlay != null && !streamPlay.IsDisposed)
            {
                streamPlay.Text = cancellation == null ? "Play" : "Cancel";
                SetStreamButtons();
            }
        }
        readonly StreamSources sources;
        readonly Panel body = new Panel { Dock = DockStyle.Fill };
        readonly Label heading = Theme.Text("", Theme.Heading);
        readonly Label status = Theme.Text("");
        readonly FlowLayoutPanel toolbar = Theme.Tools();
        readonly TextBox search = new TextBox { AccessibleName = "Search titles", Width = 248, BorderStyle = BorderStyle.FixedSingle,
            BackColor = Theme.Surface, ForeColor = Theme.Ink };
        readonly ComboBox origin = Theme.Combo("Catalog", 116);
        readonly ComboBox category = Theme.Combo("Movie category", 132);
        readonly System.Windows.Forms.Timer debounce = new System.Windows.Forms.Timer { Interval = 330 };
        readonly SemaphoreSlim imageSlots = new SemaphoreSlim(5);
        CancellationTokenSource work = new CancellationTokenSource();
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        CancellationTokenSource streams = new CancellationTokenSource();
        Screen screen = Screen.Movies, fromDetails = Screen.Movies;
        readonly Dictionary<Screen, GlassButton> navigation = new Dictionary<Screen, GlassButton>();
        bool updatingToolbar, downloading, playing;
        Title detail;
        Episode episode;
        readonly HashSet<string> playedInDetails = new HashSet<string>();
        ListBox available;
        ComboBox episodes;
        Label streamStatus;
        Button streamPlay, streamDownload;
        int offset, animePage;
        string previousSearch = "";
        Button more;

        // The iPlex host owns the player, including fullscreen and Picture in Picture.
        internal Func<PlaybackSource, string, string, double, Action<double, bool>, CancellationToken, Task<bool>> PlayVideo { get; set; }
        bool initialized;
        int activation;

        internal StreamPanel(LocalLibrary library, Network network, ILinkedPlex plex)
        {
            this.library = library; this.network = network;
            catalog = new Catalog(network); anime = new AnimeCatalog(network); this.plex = plex; sources = new StreamSources(network);
            AccessibleName = "iStream";
            Font = Theme.Body;
            ForeColor = Theme.Ink;
            BackColor = Theme.Background;
            AutoScaleMode = AutoScaleMode.Inherit;
            var rail = Theme.Tools();
            rail.AccessibleName = "iStream navigation";
            AddNavigation(rail, Screen.Movies, NavigationIcon.Movies, "Movies");
            AddNavigation(rail, Screen.Television, NavigationIcon.Television, "TV Shows");
            AddNavigation(rail, Screen.Anime, NavigationIcon.Anime, "Anime");
            AddNavigation(rail, Screen.Watchlist, NavigationIcon.Watchlist, "Watchlist");
            AddNavigation(rail, Screen.History, NavigationIcon.History, "Continue Watching");
            AddNavigation(rail, Screen.Downloads, NavigationIcon.Downloads, "Downloads");
            rail.Controls.Add(TabButton(NavigationIcon.Settings, "Settings", OpenSettings));

            var page = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                Margin = Padding.Empty, Padding = new Padding(12, 6, 12, 8) };
            page.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            page.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            page.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            heading.AutoSize = false;
            heading.AutoEllipsis = true;
            heading.Height = 35;
            heading.TextAlign = ContentAlignment.MiddleLeft;
            SizeChanged += delegate { FitToolbar(); };
            status.ForeColor = Theme.Muted;
            status.Margin = new Padding(3, 3, 3, 0);
            status.TextChanged += delegate { status.Visible = status.Text.Length != 0; };
            status.Visible = false;
            page.Controls.Add(rail, 0, 0);
            page.Controls.Add(toolbar, 0, 1);
            page.Controls.Add(body, 0, 2);
            page.Controls.Add(status, 0, 3);
            Controls.Add(page);

            origin.Items.AddRange(new object[] { "Discover", "Plex Library" });
            origin.SelectedIndex = 0;
            category.Items.AddRange(Catalog.Categories);
            category.SelectedItem = Catalog.CategoryLabel(library.Values.MovieCategory);
            origin.SelectedIndexChanged += delegate { if (!updatingToolbar) QueueBrowse(false); };
            category.SelectedIndexChanged += delegate
            {
                if (updatingToolbar || category.SelectedItem == null) return;
                library.Values.MovieCategory = (string)category.SelectedItem;
                library.Save();
                QueueBrowse(false);
            };
            search.TextChanged += delegate { if (!updatingToolbar) QueueBrowse(true); };
            debounce.Tick += delegate { debounce.Stop(); LoadBrowse(); };
        }

        void FitToolbar()
        {
            heading.Width = Math.Max(1, ClientSize.Width - 120);
            int reserved = screen == Screen.Movies ? 350 : screen == Screen.Television ? 220 : 100;
            search.Width = Math.Max(110, Math.Min(300, ClientSize.Width - reserved));
        }

        internal void ActivatePanel()
        {
            if (IsDisposed || initialized) return;
            initialized = true;
            Navigate(Screen.Movies);
        }

        internal async void RefreshPlex()
        {
            if (!initialized || IsDisposed) return;
            if (screen == Screen.Details)
            {
                if (detail.PlexServer != null) Navigate(fromDetails, previousSearch);
                else if (available != null && !available.IsDisposed)
                    await LoadStreams(activation, false);
            }
            else if ((screen == Screen.Movies || screen == Screen.Television) && origin.SelectedIndex == 1)
                LoadBrowse();
            else if (screen == Screen.Watchlist || screen == Screen.History) Navigate(screen);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            // Returning to a title should not revive autoplay from a previous visit.
            // Hiding the host for PiP keeps the current title and autoplay queue active.
            if (!Visible && !(playing && buffering == null && Parent != null && !Parent.Visible))
            {
                activation++;
                if (buffering != null) buffering.Cancel();
            }
            base.OnVisibleChanged(e);
        }

        internal void SetOLED(bool oled)
        {
            if (Theme.OLED == oled) return;
            var surface = Theme.Surface;
            var background = Theme.Background;
            Theme.OLED = oled;
            Recolor(this, surface, background);
            foreach (var control in new Control[] { search, origin, category })
                if (control.Parent == null) control.BackColor = Theme.Surface;
        }

        static void Recolor(Control root, Color surface, Color background)
        {
            if (root.BackColor == surface) root.BackColor = Theme.Surface;
            else if (root.BackColor == background) root.BackColor = Theme.Background;
            foreach (Control child in root.Controls) Recolor(child, surface, background);
            root.Invalidate();
        }

        static GlassButton TabButton(NavigationIcon icon, string text, Action action)
        {
            int width = TextRenderer.MeasureText(text, Theme.Tab).Width + 42;
            var button = new GlassButton { Text = text, Icon = icon, AccessibleName = text, UseMnemonic = false,
                Size = new Size(width, Math.Max(34, Theme.Tab.Height + 12)), TextAlign = ContentAlignment.MiddleLeft,
                Padding = new Padding(8, 0, 8, 0), Margin = new Padding(1), Font = Theme.Tab, IsNavigation = true };
            button.Click += delegate { action(); };
            return button;
        }

        void AddNavigation(FlowLayoutPanel rail, Screen destination, NavigationIcon icon, string text)
        {
            var button = TabButton(icon, text, () => Navigate(destination));
            navigation.Add(destination, button);
            rail.Controls.Add(button);
        }

        void QueueBrowse(bool wait)
        {
            if (screen != Screen.Movies && screen != Screen.Television && screen != Screen.Anime) return;
            work.Cancel();
            debounce.Stop();
            if (wait) debounce.Start();
            else LoadBrowse();
        }

        void Navigate(Screen destination, string restoredSearch = "")
        {
            debounce.Stop();
            streams.Cancel();
            work.Cancel();
            screen = destination;
            FitToolbar();
            status.Text = "";
            foreach (var pair in navigation)
                pair.Value.Selected = pair.Key == screen;

            updatingToolbar = true;
            try
            {
                ClearToolbar();
                search.Text = restoredSearch;
                if (screen == Screen.Movies || screen == Screen.Television || screen == Screen.Anime)
                {
                    var searchLabel = Theme.Text("Search", Theme.Small);
                    searchLabel.Margin = new Padding(2, 6, 6, 0);
                    toolbar.Controls.Add(searchLabel);
                    toolbar.Controls.Add(search);
                    if (screen != Screen.Anime)
                    {
                        toolbar.Controls.Add(origin);
                        toolbar.Controls.Add(category);
                    }
                    LoadBrowse();
                }
                else
                {
                    if (screen == Screen.Downloads) ShowDownloads();
                    else
                    {
                        ClearBody();
                        var items = screen == Screen.Watchlist ? library.Values.Watchlist.ToArray() :
                            library.Values.History.GroupBy(item => item.Title.Key).Select(records => records.First().Title).ToArray();
                        if (items.Length == 0)
                            ShowEmpty(screen == Screen.Watchlist ? "Your watchlist is empty" : "Nothing to continue yet",
                                screen == Screen.Watchlist ? "Save movies and shows from their details page." : "Partially watched titles appear here.");
                        var token = NewWork();
                        if (items.Length > 0) AddCards(MakeGrid(), items, token);
                    }
                }
            }
            finally { updatingToolbar = false; }
        }

        CancellationToken NewWork()
        {
            work.Cancel();
            work.Dispose();
            work = new CancellationTokenSource();
            return work.Token;
        }

        void ClearToolbar()
        {
            toolbar.Controls.Remove(heading);
            foreach (Control child in toolbar.Controls.Cast<Control>().ToArray())
            {
                toolbar.Controls.Remove(child);
                if (child != search && child != origin && child != category) child.Dispose();
            }
        }

        void ClearBody()
        {
            more = null;
            foreach (Control child in body.Controls.Cast<Control>().ToArray())
            {
                body.Controls.Remove(child);
                child.Dispose();
            }
        }

        async void LoadBrowse()
        {
            if (screen != Screen.Movies && screen != Screen.Television && screen != Screen.Anime) return;
            var token = NewWork();
            string type = screen == Screen.Movies ? "movie" : "series";
            bool animeCatalog = screen == Screen.Anime;
            bool plexCatalog = !animeCatalog && origin.SelectedIndex == 1;
            string query = search.Text.Trim();
            category.Visible = type == "movie" && !plexCatalog && library.Values.ShowCategories && query.Length == 0;
            string categoryName = category.Visible ? Catalog.CategoryLabel(library.Values.MovieCategory) : "All Movies";
            ClearBody();
            var content = MakeGrid();
            status.Text = "Loading titles…";
            try
            {
                Title[] items;
                bool hasMore;
                animePage = 1;
                if (animeCatalog)
                {
                    var page = await anime.Browse(query, 1, token);
                    items = page.Item1;
                    hasMore = page.Item2;
                }
                else
                {
                    items = plexCatalog ? await plex.Browse(type, query, 0, token)
                        : await catalog.Browse(type, query, categoryName, token);
                    hasMore = plexCatalog && items.Length == 100;
                }
                if (token.IsCancellationRequested) return;
                offset = items.Length;
                AddCards(content, items, token);
                status.Text = "";
                if (items.Length == 0) ShowEmpty("No matching titles", "Try a different search or category.");
                if (hasMore)
                {
                    more = Theme.Button("Load More", async delegate { await LoadMore(content, type, query, token); });
                    content.Controls.Add(more);
                }
            }
            catch (Exception ex) { if (!token.IsCancellationRequested) status.Text = BrowsingError(ex); }
        }

        async Task LoadMore(FlowLayoutPanel content, string type, string query, CancellationToken token)
        {
            var button = more;
            if (button == null) return;
            button.Enabled = false;
            try
            {
                bool animeCatalog = screen == Screen.Anime;
                Title[] items;
                bool hasMore;
                if (animeCatalog)
                {
                    var page = await anime.Browse(query, animePage + 1, token);
                    items = page.Item1;
                    hasMore = page.Item2;
                }
                else
                {
                    items = await plex.Browse(type, query, offset, token);
                    hasMore = items.Length == 100;
                }
                if (token.IsCancellationRequested) return;
                content.Controls.Remove(button);
                offset += items.Length;
                if (animeCatalog) animePage++;
                AddCards(content, items, token);
                if (hasMore) content.Controls.Add(button);
                else { more = null; button.Dispose(); }
            }
            catch (Exception ex) { if (!token.IsCancellationRequested) status.Text = BrowsingError(ex); }
            finally { if (!button.IsDisposed) button.Enabled = true; }
        }

        static string BrowsingError(Exception error)
        {
            return error is IOException ? error.Message : "Couldn’t load titles. Check your connection and retry.";
        }

        FlowLayoutPanel MakeGrid()
        {
            var grid = new FlowLayoutPanel { Dock = DockStyle.Fill, WrapContents = true, AutoScroll = true,
                Padding = new Padding(1, 6, 8, 6) };
            body.Controls.Add(new ScrollViewport(grid));
            return grid;
        }

        void AddCards(FlowLayoutPanel content, IEnumerable<Title> items, CancellationToken token)
        {
            content.SuspendLayout();
            try
            {
                foreach (var item in items)
                {
                    var card = new PosterButton(item, async delegate { await OpenDetails(item); });
                    content.Controls.Add(card);
                    SetPoster(card, card.SetArt, item, token);
                }
            }
            finally { content.ResumeLayout(); }
        }

        async void SetPoster(Control owner, Action<Image> display, Title item, CancellationToken token)
        {
            if (String.IsNullOrEmpty(item.Poster)) return;
            Image art = null;
            try
            {
                await imageSlots.WaitAsync(token);
                try
                {
                    var bytes = item.PlexServer == null ? await CatalogPoster(item.Poster, token) : await plex.Poster(item, token);
                    if (bytes == null || bytes.Length > 8 * 1024 * 1024) return;
                    using (var input = new MemoryStream(bytes))
                    using (var decoded = Image.FromStream(input)) art = new Bitmap(decoded);
                }
                finally { imageSlots.Release(); }
                if (owner.IsDisposed || token.IsCancellationRequested) return;
                var poster = art;
                display(poster);
                owner.Disposed += delegate { poster.Dispose(); };
                art = null;
            }
            catch (Exception) { /* Posters are optional. Keep the placeholder if artwork fails. */ }
            finally { if (art != null) art.Dispose(); }
        }

        async Task<byte[]> CatalogPoster(string address, CancellationToken token)
        {
            var bytes = await network.Image(address, token);
            var url = Network.WebUri(address);
            const string smallPoster = "/poster/small/";
            if (url != null && url.Host == "images.metahub.space" && url.AbsolutePath.StartsWith(smallPoster, StringComparison.Ordinal) &&
                bytes != null && bytes.Length >= 12 && bytes[8] == 'W' && bytes[9] == 'E' && bytes[10] == 'B' && bytes[11] == 'P')
            {
                // Cinemeta can return WebP for small posters. GDI+ can read the larger JPEG variant.
                var large = new UriBuilder(url) { Path = "/poster/large/" + url.AbsolutePath.Substring(smallPoster.Length) };
                return await network.Image(large.Uri.AbsoluteUri, token);
            }
            return bytes;
        }

        async Task OpenDetails(Title item)
        {
            if (screen != Screen.Details)
            {
                fromDetails = screen;
                previousSearch = search.Text;
            }
            int visit = activation;
            screen = Screen.Details;
            debounce.Stop();
            streams.Cancel();
            var token = NewWork();
            detail = item;
            episode = null;
            playedInDetails.Clear();
            ClearBody();
            ClearToolbar();
            toolbar.Controls.Add(Theme.Button("Back", () => Navigate(fromDetails, previousSearch)));
            heading.Text = item.Name;
            toolbar.Controls.Add(heading);
            status.Text = "Loading details…";
            try
            {
                Title resolved;
                try { resolved = item.Anime ? await anime.Details(item, token) : item.PlexServer == null ? await catalog.Details(item, token) : await plex.Details(item, token); }
                catch (Exception)
                {
                    if (token.IsCancellationRequested || item.Type != "movie") throw;
                    resolved = item;
                }
                if (token.IsCancellationRequested) return;
                detail = resolved;
                status.Text = "";
                BuildDetails();
                await LoadStreams(visit);
            }
            catch (Exception ex) { if (!token.IsCancellationRequested) status.Text = BrowsingError(ex); }
        }

        void BuildDetails()
        {
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Absolute, 220));
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            var info = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false,
                AutoScroll = true, Padding = new Padding(0, 6, 12, 10) };
            var summary = Theme.Text(detail.Summary);
            summary.ForeColor = Theme.Muted;
            var saved = Theme.Button("", delegate { });
            saved.Font = Theme.Small;
            saved.Padding = new Padding(2);
            Action setSavedName = () => saved.Text = library.Values.Watchlist.Any(item => item.Key == detail.Key)
                ? "Remove from Watchlist" : "Add to Watchlist";
            setSavedName();
            saved.Click += delegate
            {
                if (library.Values.Watchlist.RemoveAll(item => item.Key == detail.Key) == 0)
                    library.Values.Watchlist.Insert(0, detail);
                library.Save();
                setSavedName();
            };
            info.Controls.Add(saved);
            episodes = null;
            if (detail.Type == "series")
            {
                info.Controls.Add(Theme.Text("Episode", Theme.CardTitle));
                episodes = Theme.Combo("Episode", 245);
                episodes.Items.AddRange(detail.Episodes ?? new Episode[0]);
                episodes.DropDownWidth = 420;
                if (episodes.Items.Count > 0)
                {
                    var last = library.Values.History.FirstOrDefault(item => item.Title.Key == detail.Key);
                    episode = last == null || last.Episode == null ? detail.Episodes[0] :
                        detail.Episodes.FirstOrDefault(item => item.Id == last.Episode.Id) ?? detail.Episodes[0];
                    episodes.SelectedItem = episode;
                }
                episodes.SelectedIndexChanged += async delegate
                {
                    episode = episodes.SelectedItem as Episode;
                    await LoadStreams(activation);
                };
                info.Controls.Add(episodes);
            }
            if (!String.IsNullOrEmpty(detail.Poster))
            {
                var poster = new PictureBox { Width = 136, Height = 193, SizeMode = PictureBoxSizeMode.Zoom,
                    Visible = false, Margin = new Padding(3, 8, 3, 8) };
                info.Controls.Add(poster);
                SetPoster(poster, art => { poster.Image = art; poster.Visible = true; }, detail, work.Token);
            }
            if (!String.IsNullOrWhiteSpace(detail.Year)) info.Controls.Add(Theme.Text(detail.Year));
            if (!String.IsNullOrWhiteSpace(detail.Summary)) info.Controls.Add(summary);
            var list = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4,
                Padding = new Padding(10, 6, 0, 0) };
            list.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            list.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            list.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            list.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            list.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            var caption = Theme.Text("Available Streams", Theme.CardTitle);
            streamStatus = Theme.Text("");
            streamStatus.ForeColor = Theme.Muted;
            streamStatus.Visible = false;
            streamStatus.TextChanged += delegate { streamStatus.Visible = streamStatus.Text.Length != 0; };
            list.Controls.Add(caption, 0, 0);
            list.Controls.Add(streamStatus, 0, 1);
            available = Theme.List("Available streams");
            available.DoubleClick += delegate { PlayFromList(); };
            available.KeyDown += delegate(object sender, KeyEventArgs args)
            {
                if (args.KeyCode == Keys.Enter) { args.Handled = args.SuppressKeyPress = true; PlayFromList(); }
            };
            available.SelectedIndexChanged += delegate {
                if (!changingSources && available.SelectedItem != null) pickedSource = true;
                SetStreamButtons();
            };
            list.Controls.Add(new ScrollViewport(available), 0, 2);
            var buttons = Theme.Tools();
            streamPlay = Theme.Button("Play", PlayFromList);
            ((GlassButton)streamPlay).Selected = true;
            streamDownload = Theme.Button("Download", async delegate { await DownloadFromList(); });
            buttons.Controls.AddRange(new Control[] { streamPlay, streamDownload, Theme.Button("Refresh", async delegate { await LoadStreams(activation); }) });
            if (detail.Anime)
            {
                var browserButton = Theme.Button("Watch in Browser", () => ShowAnimeLinks(buttons));
                browserButton.Enabled = AnimeCatalog.Enabled(library.Values).Any();
                buttons.Controls.Add(browserButton);
            }
            list.Controls.Add(buttons, 0, 3);
            layout.Controls.Add(new ScrollViewport(info), 0, 0);
            layout.Controls.Add(list, 1, 0);
            var selector = episodes;
            layout.SizeChanged += delegate
            {
                int width = Math.Max(176, Math.Min(280, layout.ClientSize.Width * 42 / 100));
                layout.ColumnStyles[0].Width = width;
                int contentWidth = width - 44;
                summary.MaximumSize = new Size(contentWidth, 0);
                saved.MaximumSize = new Size(contentWidth, 0);
                if (selector != null) selector.Width = contentWidth;
            };
            body.Controls.Add(layout);
        }

        void ShowAnimeLinks(Control anchor)
        {
            var menu = new ContextMenuStrip();
            var title = detail;
            foreach (var site in AnimeCatalog.Enabled(library.Values))
            {
                var url = site.Link(title);
                menu.Items.Add(site.name + (site.query == null ? " · Website" : ""), null, (_, __) =>
                {
                    try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url.AbsoluteUri) { UseShellExecute = true }); }
                    catch (Exception) { streamStatus.Text = "Couldn’t open your browser."; }
                });
            }
            menu.Closed += (_, __) => menu.Dispose();
            menu.Show(anchor, new Point(0, anchor.Height));
        }

        async Task LoadStreams(int visit, bool allowAutoplay = true)
        {
            streams.Cancel();
            streams.Dispose();
            streams = new CancellationTokenSource();
            var token = streams.Token;
            var item = detail;
            var chosenEpisode = episode;
            available.Items.Clear();
            pickedSource = false;
            SetStreamButtons();
            if (item.Type == "series" && chosenEpisode == null) { streamStatus.Text = "No episodes are available."; return; }
            streamStatus.Text = "Checking sources…";
            var results = new Dictionary<Uri, PlaybackSource>();
            var requests = (item.Anime ? anime.Streams(item, chosenEpisode, library.Values, token) :
                sources.Requests(item, chosenEpisode, library.Values, token)).ToList();
            requests.Insert(0, StreamSources.Optional(() => plex.LinkedPlexStreams(item, chosenEpisode, token), token));
            try
            {
                while (requests.Count != 0)
                {
                    var done = await Task.WhenAny(requests);
                    requests.Remove(done);
                    var batch = await done;
                    if (token.IsCancellationRequested) return;
                    foreach (var stream in batch)
                        if ((stream.IsPlex || !results.ContainsKey(stream.Url)) && AudioPreferences.Accepts(stream, library.Values))
                            results[stream.Url] = stream;
                    if (batch.Length != 0)
                    {
                        // Plex can finish after the public catalogs. Promote it unless the user chose a row.
                        var selected = pickedSource ? available.SelectedItem : null;
                        changingSources = true;
                        available.BeginUpdate();
                        try
                        {
                            available.Items.Clear();
                            available.Items.AddRange(VideoQuality.Ordered(results.Values).ToArray());
                            available.SelectedItem = selected;
                            if (available.SelectedIndex < 0 && available.Items.Count != 0) available.SelectedIndex = 0;
                        }
                        finally { available.EndUpdate(); changingSources = false; }
                    }
                }
                if (token.IsCancellationRequested) return;
                streamStatus.Text = available.Items.Count != 0 ? "" : item.Anime
                    ? "No in-app streams match your settings. Try Watch in Browser."
                    : "No available streams match your settings.";
                var key = chosenEpisode == null ? item.Key : chosenEpisode.Id;
                if (allowAutoplay && !pickedSource && library.Values.AutoPlayHighestQuality && Visible && visit == activation && !playing &&
                    !playedInDetails.Contains(key) && available.Items.Count != 0)
                    await PlaySources(item, chosenEpisode, available.Items.Cast<PlaybackSource>().ToArray(), true, token);
            }
            catch (Exception) { if (!token.IsCancellationRequested) streamStatus.Text = "Couldn’t finish checking sources."; }
        }

        void SetStreamButtons()
        {
            if (streamPlay == null || streamPlay.IsDisposed) return;
            var source = available.SelectedItem as PlaybackSource;
            streamPlay.Enabled = buffering != null || (source != null && !playing);
            streamDownload.Enabled = source != null && source.Downloadable && !downloading;
        }

        async void PlayFromList()
        {
            if (buffering != null) { buffering.Cancel(); return; }
            var source = available.SelectedItem as PlaybackSource;
            if (source != null) await PlaySources(detail, episode, new[] { source }, false, streams.Token);
        }

        async Task PlaySources(Title title, Episode chapter, PlaybackSource[] choices, bool automatic, CancellationToken token)
        {
            var player = PlayVideo;
            if (playing || choices.Length == 0 || player == null || !Visible || token.IsCancellationRequested) return;
            int visit = activation;
            playing = true;
            SetStreamButtons();
            playedInDetails.Add(chapter == null ? title.Key : chapter.Id);
            string name = title.Name + (chapter == null ? "" : " · " + chapter);
            try
            {
                foreach (var source in choices)
                {
                    bool finished = await player(source, name, library.Values.Language, library.Position(title, chapter),
                        (seconds, completed) => library.Record(title, chapter, seconds, completed), token);
                    if (finished || token.IsCancellationRequested || visit != activation || !Visible) return;
                }
                status.Text = automatic ? "No eligible streams could be played. Choose a different source."
                    : choices[0].Url.IsFile ? "This downloaded video could not be played."
                    : "This stream could not be played. Try another source.";
            }
            catch (Exception ex)
            {
                if (!token.IsCancellationRequested && visit == activation && Visible)
                    status.Text = ex is InvalidOperationException ? ex.Message : "The video player couldn’t start.";
            }
            finally
            {
                playing = false;
                if (!IsDisposed) SetStreamButtons();
            }
        }

        async Task DownloadFromList()
        {
            var source = available.SelectedItem as PlaybackSource;
            if (source == null || downloading || !source.Downloadable) return;
            downloading = true;
            SetStreamButtons();
            status.Text = "Downloading " + detail.Name + "…";
            try
            {
                await library.Download(detail, episode, source, network, lifetime.Token);
                if (IsDisposed) return;
                status.Text = "Download saved.";
                if (screen == Screen.Downloads) ShowDownloads();
            }
            catch (Exception) { if (!IsDisposed) status.Text = "The video could not be downloaded."; }
            finally { downloading = false; if (!IsDisposed && screen == Screen.Details) SetStreamButtons(); }
        }

        void ShowEmpty(string title, string description)
        {
            ClearBody();
            var layout = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 4 };
            layout.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.AutoSize));
            layout.RowStyles.Add(new RowStyle(SizeType.Percent, 50));
            var heading = Theme.Text(title, Theme.Heading);
            var note = Theme.Text(description);
            note.ForeColor = Theme.Muted;
            heading.Anchor = note.Anchor = AnchorStyles.None;
            layout.Controls.Add(heading, 0, 1);
            layout.Controls.Add(note, 0, 2);
            body.Controls.Add(layout);
        }

        void ShowDownloads()
        {
            NewWork();
            ClearBody();
            ClearToolbar();
            var items = library.Values.Downloads.Where(item => File.Exists(library.VideoPath(item))).ToArray();
            if (items.Length == 0)
            {
                ShowEmpty("No downloads yet", "Download a video to watch it offline.");
                return;
            }

            var list = Theme.List("Downloaded videos");
            list.Items.AddRange(items);
            Action open = async delegate
            {
                var item = list.SelectedItem as SavedVideo;
                if (item == null) return;
                var source = library.DownloadedSource(item);
                if (source == null) { ShowDownloads(); return; }
                await PlaySources(item.Title, item.Episode, new[] { source }, false, work.Token);
            };
            list.DoubleClick += delegate { open(); };
            list.KeyDown += (_, args) =>
            {
                if (args.KeyCode == Keys.Enter) { args.Handled = args.SuppressKeyPress = true; open(); }
            };
            list.SelectedIndex = 0;
            toolbar.Controls.Add(Theme.Button("Play Download", open));
            toolbar.Controls.Add(Theme.Button("Delete Download", () =>
            {
                var item = list.SelectedItem as SavedVideo;
                if (item == null || MessageBox.Show(this, "Delete this download?", "iStream", MessageBoxButtons.YesNo) != DialogResult.Yes) return;
                try
                {
                    File.Delete(library.VideoPath(item));
                    library.Values.Downloads.Remove(item);
                    library.Save();
                    ShowDownloads();
                }
                catch (IOException) { status.Text = "The download could not be deleted."; }
            }));
            body.Controls.Add(new ScrollViewport(list));
        }

        void OpenSettings()
        {
            if (playing) return;
            debounce.Stop();
            streams.Cancel();
            work.Cancel();
            using (var settings = new SettingsWindow(library, sources, ServerName))
            {
                settings.ShowDialog(FindForm());
                if (settings.ManagePlex && !IsDisposed && OpenPlexSettings != null) OpenPlexSettings();
            }
            if (!IsDisposed) Navigate(screen == Screen.Details ? fromDetails : screen,
                screen == Screen.Details ? previousSearch : search.Text);
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                debounce.Dispose();
                work.Cancel();
                streams.Cancel();
                lifetime.Cancel();
                work.Dispose();
                streams.Dispose();
                lifetime.Dispose();
                network.Dispose();
                foreach (var control in new Control[] { search, origin, category, heading })
                    if (control.Parent == null) control.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
