using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Windows.Forms;

namespace MKei
{
    /// <summary>
    /// Microphone tools: gain, volume, noise suppression (RNNoise), noise gate, bass/mid/treble, a one-knob
    /// compressor, voice pitch and echo, plus a live level meter and "hear yourself" (left column), and the
    /// VST3 plugin chain and voice filter files (right column). Edits <see cref="MicSettings"/> in place;
    /// the running pipeline reads it live.
    /// </summary>
    public sealed class MicEditor : Form
    {
        private const int PluginsLeft = 470; // left edge of the plugins column
        private readonly MicPipeline _pipeline;
        private readonly MicSettings _s;
        private readonly Panel _meterFill = new() { BackColor = Theme.Sage, Size = new Size(0, 8) };
        private readonly RoundedButton _test = new();
        private readonly System.Windows.Forms.Timer _meterTimer = new() { Interval = 50 };
        private readonly List<(FlatSlider Slider, Label Value, Func<int, string> Format, Func<int> Get)> _rows = new();
        private readonly ListBox _plugins = new();

        public MicEditor(string micName, MicPipeline pipeline)
        {
            _pipeline = pipeline;
            _s = pipeline.Settings;
            ToolDialog.Style(this, micName, 740, 900);

            var meterTrack = new Panel { BackColor = Theme.TrackOff, Location = new Point(24, 56), Size = new Size(240, 8) };
            meterTrack.Controls.Add(_meterFill);
            Controls.Add(meterTrack);
            _meterTimer.Tick += (_, _) => _meterFill.Width = (int)(Math.Min(1f, _pipeline.Level) * meterTrack.Width);
            _meterTimer.Start();

            _test.BackColor = Theme.Window;
            _test.Size = new Size(140, 30);
            _test.Location = new Point(276, 45);
            _test.Click += (_, _) =>
            {
                // Throws if the default output is a virtual cable or the device can't open; that used to crash MKei.
                try { _pipeline.SetMonitoring(!_pipeline.Monitoring); }
                catch (Exception ex) { MessageBox.Show(this, ex.Message, "Couldn't test this microphone", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
                UpdateTestButton();
            };
            Controls.Add(_test);
            UpdateTestButton();
            Controls.Add(Note("Test lets you hear yourself - use headphones to avoid feedback.", 24, 80, 410));

            static string OffOr(int v) => v == 0 ? "Off" : $"{v}%";
            int y = 110;
            AddRow("Gain", -12, 24, ToolDialog.Db, () => _s.Gain, v => _s.Gain = v, ref y);
            AddRow("Volume", 0, 200, v => $"{v}%", () => _s.Volume, v => _s.Volume = v, ref y);
            AddRow("Noise suppression", 0, 100, OffOr, () => _s.Suppression, v => _s.Suppression = v, ref y);
            AddRow("Noise gate", 0, 100, v => v == 0 ? "Off" : $"{-70 + v * 0.45f:0} dB", () => _s.Gate, v => _s.Gate = v, ref y);
            AddRow("Bass", -12, 12, ToolDialog.Db, () => _s.Bass, v => _s.Bass = v, ref y);
            AddRow("Mid", -12, 12, ToolDialog.Db, () => _s.Mid, v => _s.Mid = v, ref y);
            AddRow("Treble", -12, 12, ToolDialog.Db, () => _s.Treble, v => _s.Treble = v, ref y);
            AddRow("Level out my voice", 0, 100, OffOr, () => _s.Compressor, v => _s.Compressor = v, ref y);
            AddRow("Voice pitch", -12, 12, ToolDialog.Semitones, () => _s.Pitch, v => _s.Pitch = v, ref y);
            AddRow("Echo", 0, 100, OffOr, () => _s.Echo, v => _s.Echo = v, ref y);
            Controls.Add(Note("Gain boosts the microphone before every tool; Volume sets the final level.\nNoise suppression: RNNoise (Xiph.Org / Mozilla, BSD-3-Clause).", 24, y + 2, 410, 32));

            BuildPluginColumn();

            var reset = ToolDialog.ResetAndDone(this, y + 44);
            reset.Left = PluginsLeft + 222; // under the plugins column, at the window's right edge
            ((Control)AcceptButton!).Left = PluginsLeft + 330;
            reset.Click += (_, _) =>
            {
                _s.ResetTools();
                RefreshRows();
            };
        }

        private static Label Note(string text, int x, int y, int width, int height = 18) =>
            new() { Text = text, Font = Theme.BodySmall, ForeColor = Theme.InkFaint, Location = new Point(x, y), Size = new Size(width, height) };

        // ---------------- Plugins and voice filters ----------------

        private void BuildPluginColumn()
        {
            Controls.Add(Caption("Voice plugins (VST3)", 110));
            Controls.Add(Note("They run after the built-in tools, top to bottom. Plugins are third-party programs; one that crashes closes MKei.", PluginsLeft, 132, 410, 32));

            _plugins.SetBounds(PluginsLeft, 170, 410, 200);
            _plugins.BackColor = Theme.Card;
            _plugins.ForeColor = Theme.Ink;
            _plugins.BorderStyle = BorderStyle.FixedSingle;
            _plugins.IntegralHeight = false;
            _plugins.DoubleClick += (_, _) => OpenPlugin();
            Controls.Add(_plugins);
            RefreshPlugins();

            Button(PluginsLeft, 380, "Add plugin…", ButtonVariant.Solid, AddPlugin);
            Button(PluginsLeft + 140, 380, "Open", ButtonVariant.Ghost, OpenPlugin);
            Button(PluginsLeft + 280, 380, "Remove", ButtonVariant.Ghost, RemovePlugin);

            Controls.Add(Caption("Voice filter", 444));
            Controls.Add(Note("Save this microphone's settings and plugins to a file, or load one (for example on another computer).", PluginsLeft, 466, 410, 32));
            Button(PluginsLeft, 504, "Save filter…", ButtonVariant.Ghost, SaveFilter);
            Button(PluginsLeft + 140, 504, "Import filter…", ButtonVariant.Ghost, ImportFilter);
        }

        private static Label Caption(string text, int y)
        {
            var caption = ToolDialog.Caption(text, y);
            caption.Left = PluginsLeft;
            return caption;
        }

        private void Button(int x, int y, string text, ButtonVariant variant, Action onClick)
        {
            var b = new RoundedButton { Text = text, Variant = variant, BackColor = Theme.Window, Size = new Size(130, 32), Location = new Point(x, y) };
            b.Click += (_, _) => onClick();
            Controls.Add(b);
        }

        private void RefreshPlugins()
        {
            int selected = _plugins.SelectedIndex;
            _plugins.Items.Clear();
            foreach (var e in _pipeline.Plugins)
                _plugins.Items.Add(e.Plugin != null ? e.Name : $"{e.Name} (not loaded: {e.Error})");
            if (_plugins.Items.Count > 0) _plugins.SelectedIndex = Math.Clamp(selected, 0, _plugins.Items.Count - 1);
        }

        private static string Vst3Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "VST3");

        private void AddPlugin()
        {
            using var dialog = new OpenFileDialog
            {
                Title = "Choose a VST3 plugin",
                Filter = "VST3 plugins (*.vst3)|*.vst3",
                InitialDirectory = Directory.Exists(Vst3Folder) ? Vst3Folder : "",
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                Cursor = Cursors.WaitCursor;
                _pipeline.AddPlugin(BundleOf(dialog.FileName));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "The plugin could not be added", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { Cursor = Cursors.Default; }
            RefreshPlugins();
            _plugins.SelectedIndex = _plugins.Items.Count - 1;
        }

        /// <summary>For the binary inside a bundle (X.vst3\Contents\x86_64-win\X.vst3), the bundle folder, so the saved path survives updates.</summary>
        private static string BundleOf(string file)
        {
            var arch = Directory.GetParent(file);
            var bundle = arch?.Parent?.Parent;
            return arch?.Name == "x86_64-win" && arch.Parent?.Name == "Contents" && bundle != null
                   && bundle.Name.EndsWith(".vst3", StringComparison.OrdinalIgnoreCase) ? bundle.FullName : file;
        }

        private void OpenPlugin()
        {
            if (_plugins.SelectedIndex < 0) return;
            var entry = _pipeline.Plugins[_plugins.SelectedIndex];
            try
            {
                if (entry.Plugin == null) throw new InvalidOperationException(entry.Error ?? "This plugin is not loaded.");
                entry.Plugin.ShowEditor(this);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, entry.Name, MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
        }

        private void RemovePlugin()
        {
            if (_plugins.SelectedIndex < 0) return;
            var entry = _pipeline.Plugins[_plugins.SelectedIndex];
            if (MessageBox.Show(this, $"Remove {entry.Name} from this microphone?", "Remove plugin", MessageBoxButtons.YesNo, MessageBoxIcon.Question) != DialogResult.Yes)
                return;
            _pipeline.RemovePlugin(_plugins.SelectedIndex);
            RefreshPlugins();
        }

        private void SaveFilter()
        {
            using var dialog = new SaveFileDialog { Title = "Save voice filter", Filter = VoiceFilter.DialogFilter, DefaultExt = VoiceFilter.Extension, FileName = "My voice" };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try { VoiceFilter.Save(dialog.FileName, _pipeline); }
            catch (Exception ex) { MessageBox.Show(this, ex.Message, "The voice filter could not be saved", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        private void ImportFilter()
        {
            using var dialog = new OpenFileDialog { Title = "Import voice filter", Filter = VoiceFilter.DialogFilter };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                Cursor = Cursors.WaitCursor;
                string? notes = VoiceFilter.Import(dialog.FileName, _pipeline, path => MessageBox.Show(this,
                    $"This voice filter uses a plugin from a location outside the standard VST3 folder:\n\n{path}\n\n" +
                    "Plugins are programs. Load it only if you trust this voice filter and the plugin. Load the plugin?",
                    "Import voice filter", MessageBoxButtons.YesNo, MessageBoxIcon.Warning) == DialogResult.Yes);
                Cursor = Cursors.Default;
                if (notes != null) MessageBox.Show(this, notes, "Import voice filter", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Cursor = Cursors.Default;
                MessageBox.Show(this, ex.Message, "The voice filter could not be imported", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            RefreshRows();
            RefreshPlugins();
        }

        // ---------------- Built-in tools ----------------

        private void UpdateTestButton()
        {
            _test.Text = _pipeline.Monitoring ? "Stop test" : "Test (hear yourself)";
            _test.Variant = _pipeline.Monitoring ? ButtonVariant.Solid : ButtonVariant.Ghost;
            _test.Invalidate();
        }

        private void AddRow(string label, int min, int max, Func<int, string> format, Func<int> get, Action<int> set, ref int y)
        {
            var (slider, value) = ToolDialog.Row(this, label, min, max, format, ref y);
            slider.Value = get();
            value.Text = format(get());
            slider.Scroll += (_, _) => set(slider.Value);
            _rows.Add((slider, value, format, get));
        }

        private void RefreshRows()
        {
            foreach (var row in _rows)
            {
                row.Slider.Value = row.Get();
                row.Value.Text = row.Format(row.Get());
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _meterTimer.Dispose();
            base.OnFormClosed(e);
        }
    }
}
