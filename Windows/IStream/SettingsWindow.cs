using System;
using System.Drawing;
using System.Linq;
using System.Threading;
using System.Windows.Forms;

namespace IStream.Windows
{
    internal sealed class SettingsWindow : Form
    {
        readonly LocalLibrary library;
        readonly StreamSources sources;
        readonly CancellationTokenSource lifetime = new CancellationTokenSource();
        readonly ListBox addOns = new ListBox { Width = 495, Height = 90, AccessibleName = "Installed add-ons",
            BackColor = Theme.Surface, ForeColor = Theme.Ink, HorizontalScrollbar = true };
        internal bool ManagePlex { get; private set; }

        internal SettingsWindow(LocalLibrary library, StreamSources sources, string serverName)
        {
            this.library = library; this.sources = sources;
            Text = "iStream Settings";
            ShowInTaskbar = false;
            Font = Theme.Body;
            BackColor = Theme.Background;
            ForeColor = Theme.Ink;
            Size = new Size(660, 700);
            MinimumSize = new Size(580, 480);
            StartPosition = FormStartPosition.CenterParent;
            var form = new FlowLayoutPanel { Dock = DockStyle.Fill, AutoScroll = true, FlowDirection = FlowDirection.TopDown,
                BackColor = Color.Transparent, WrapContents = false, Margin = Padding.Empty, Padding = new Padding(22, 0, 20, 0) };
            // Child margins count toward the scrollable height, including the final button.
            var playback = Theme.Text("Playback", Theme.Heading);
            playback.Margin = new Padding(3, 16, 3, 0);
            form.Controls.Add(playback);
            var audio = Theme.Combo("Preferred audio language", 260);
            audio.Items.AddRange(AudioPreferences.Choices);
            audio.SelectedItem = AudioPreferences.Choices.FirstOrDefault(item => item.Code == library.Values.Language) ?? AudioPreferences.Choices[0];
            audio.SelectedIndexChanged += delegate { library.Values.Language = ((AudioPreferences)audio.SelectedItem).Code; library.Save(); };
            form.Controls.Add(Theme.Text("Preferred audio language"));
            form.Controls.Add(audio);
            form.Controls.Add(Check("Include streams with unknown audio language", library.Values.IncludeUnknown,
                value => library.Values.IncludeUnknown = value));
            form.Controls.Add(Check("Autoplay the best Plex source, then other sources by quality", library.Values.AutoPlayHighestQuality,
                value => library.Values.AutoPlayHighestQuality = value));
            form.Controls.Add(Heading("Movies"));
            form.Controls.Add(Check("Show Movie Categories", library.Values.ShowCategories, value => library.Values.ShowCategories = value));

            form.Controls.Add(Heading("Plex"));
            var accountNote = Theme.Text(String.IsNullOrWhiteSpace(serverName)
                ? "Connect a server in iPlex Settings to check your libraries first."
                : "Using " + serverName + " from iPlex. Matching Plex versions appear first.");
            accountNote.ForeColor = Theme.Muted;
            accountNote.MaximumSize = new Size(495, 0);
            form.Controls.Add(accountNote);
            form.Controls.Add(Theme.Button("Open iPlex Settings", delegate { ManagePlex = true; Close(); }));

            form.Controls.Add(Heading("Website sources"));
            foreach (var name in StreamSources.Names)
            {
                form.Controls.Add(Check(name, !library.Values.DisabledSources.Contains(name), value =>
                {
                    if (value) library.Values.DisabledSources.Remove(name);
                    else if (!library.Values.DisabledSources.Contains(name)) library.Values.DisabledSources.Add(name);
                }));
            }
            form.Controls.Add(Heading("Anime sources"));
            var animeSites = new CheckedListBox { Width = 495, Height = 150, CheckOnClick = true, AccessibleName = "Anime sources",
                BackColor = Theme.Surface, ForeColor = Theme.Ink };
            foreach (var site in AnimeCatalog.Sites)
                animeSites.Items.Add(site.name + (site.adapter == null ? " · Browser" : ""), !library.Values.DisabledAnimeSites.Contains(site.id));
            animeSites.ItemCheck += (_, change) =>
            {
                var id = AnimeCatalog.Sites[change.Index].id;
                if (change.NewValue == CheckState.Checked) library.Values.DisabledAnimeSites.Remove(id);
                else if (!library.Values.DisabledAnimeSites.Contains(id)) library.Values.DisabledAnimeSites.Add(id);
                library.Save();
            };
            form.Controls.Add(new ScrollViewport(animeSites));
            form.Controls.Add(Heading("Streaming add-ons"));
            form.Controls.Add(Theme.Text("HTTPS or stremio:// manifest URL"));
            var input = new TextBox { Width = 495, AccessibleName = "Add-on manifest URL", BackColor = Theme.Surface, ForeColor = Theme.Ink };
            var message = Theme.Text("");
            message.MaximumSize = new Size(495, 0);
            var install = Theme.Button("Install Add-on", delegate { });
            install.Click += async delegate
            {
                install.Enabled = false;
                try
                {
                    var manifest = await sources.ValidateAddon(input.Text, lifetime.Token);
                    if (IsDisposed) return;
                    if (!library.Values.Addons.Contains(manifest.AbsoluteUri))
                    {
                        library.Values.Addons.Add(manifest.AbsoluteUri);
                        library.Save();
                        RefreshAddons();
                    }
                    input.Clear();
                    message.Text = "Add-on installed.";
                }
                catch (Exception ex) { if (!IsDisposed) message.Text = ex is ArgumentException ? ex.Message : "The add-on could not be installed."; }
                finally { if (!IsDisposed) install.Enabled = true; }
            };
            form.Controls.Add(input);
            form.Controls.Add(install);
            form.Controls.Add(message);
            form.Controls.Add(new ScrollViewport(addOns));
            form.Controls.Add(Theme.Button("Remove Selected Add-on", () =>
            {
                var selected = addOns.SelectedItem as string;
                if (selected == null) return;
                library.Values.Addons.Remove(selected);
                library.Save();
                RefreshAddons();
            }));
            RefreshAddons();
            var done = Theme.Button("Done", Close);
            done.Margin = new Padding(2, 2, 2, 20);
            done.DialogResult = DialogResult.OK;
            CancelButton = done;
            form.Controls.Add(done);
            Controls.Add(new ScrollViewport(form));
        }

        static Label Heading(string title)
        {
            var label = Theme.Text(title, Theme.Heading);
            label.Margin = new Padding(3, 22, 3, 6);
            return label;
        }

        CheckBox Check(string caption, bool initial, Action<bool> update)
        {
            var check = new CheckBox { Text = caption, AutoSize = true, Checked = initial, ForeColor = Theme.Ink, Margin = new Padding(3, 4, 3, 4) };
            check.CheckedChanged += delegate { update(check.Checked); library.Save(); };
            return check;
        }

        void RefreshAddons()
        {
            addOns.Items.Clear();
            addOns.Items.AddRange(library.Values.Addons.ToArray());
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !IsDisposed)
            {
                lifetime.Cancel();
                lifetime.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
