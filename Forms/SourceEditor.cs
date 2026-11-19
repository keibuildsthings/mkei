using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace MKei
{
    /// <summary>Per-app editor: channel layout, volume, bass/mid/treble and pitch, all applied live.</summary>
    public sealed class SourceEditor : Form
    {
        /// <summary>Indexed by <see cref="ChannelLayout"/>.</summary>
        public static readonly string[] LayoutNames = { "Original", "Mono", "Stereo", "5.1 surround", "7.1 surround" };

        private readonly Func<ChannelLayout, SourcePipeline?> _setLayout;
        private SourcePipeline? _pipeline;
        private readonly ComboBox _mode = new();
        private readonly Label _hint = new();
        private readonly List<(FlatSlider Slider, Label Value, Func<int, string> Format, int Default)> _rows = new();
        private readonly FlatSlider _volume, _bass, _mid, _treble, _pitch;
        private bool _loading;

        public SourceEditor(string appName, SourcePipeline? pipeline, Func<ChannelLayout, SourcePipeline?> setLayout)
        {
            _pipeline = pipeline;
            _setLayout = setLayout;

            Text = appName;
            ClientSize = new Size(440, 470);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Window;
            ForeColor = Theme.Ink;
            Font = Theme.Body;
            HandleCreated += (_, _) => WindowChrome.Apply(this, Theme.Window, Theme.Ink, Theme.CardBorder);

            Controls.Add(new Label { Text = appName, Font = Theme.Title, AutoSize = true, Location = new Point(22, 16) });

            Controls.Add(RowLabel("Channel layout", 64));
            _mode.DropDownStyle = ComboBoxStyle.DropDownList;
            _mode.FlatStyle = FlatStyle.Flat;
            _mode.BackColor = Theme.Card;
            _mode.ForeColor = Theme.Ink;
            _mode.Location = new Point(24, 88);
            _mode.Width = 392;
            _mode.Items.AddRange(LayoutNames);
            _mode.SelectedIndex = (int)(pipeline?.Layout ?? ChannelLayout.Original);
            _mode.SelectedIndexChanged += (_, _) => ModeChanged();
            Controls.Add(_mode);

            _hint.Text = "Original leaves this app alone. Pick a layout to process it.";
            _hint.Font = Theme.BodySmall;
            _hint.ForeColor = Theme.InkFaint;
            _hint.AutoSize = true;
            _hint.Location = new Point(24, 120);
            Controls.Add(_hint);

            int y = 150;
            _volume = AddRow("Volume", 0, 150, 100, v => $"{v}%", ref y);
            _bass = AddRow("Bass", -12, 12, 0, Db, ref y);
            _mid = AddRow("Mid", -12, 12, 0, Db, ref y);
            _treble = AddRow("Treble", -12, 12, 0, Db, ref y);
            _pitch = AddRow("Pitch", -12, 12, 0, v => v == 0 ? "0 st" : $"{v:+0;-0} st", ref y);

            _volume.Scroll += (_, _) => _pipeline?.SetVolume(_volume.Value);
            EventHandler eq = (_, _) => _pipeline?.SetEq(_bass.Value, _mid.Value, _treble.Value);
            _bass.Scroll += eq;
            _mid.Scroll += eq;
            _treble.Scroll += eq;
            _pitch.Scroll += (_, _) => _pipeline?.SetPitch(_pitch.Value);

            var reset = new RoundedButton { Text = "Reset", Variant = ButtonVariant.Ghost, BackColor = Theme.Window, Size = new Size(96, 34), Location = new Point(212, 418) };
            reset.Click += (_, _) => Reset();
            var done = new RoundedButton { Text = "Done", BackColor = Theme.Window, Size = new Size(96, 34), Location = new Point(320, 418), DialogResult = DialogResult.OK };
            Controls.Add(reset);
            Controls.Add(done);
            AcceptButton = done;

            LoadValues();
        }

        private static string Db(int v) => v == 0 ? "0 dB" : $"{v:+0;-0} dB";

        private static Label RowLabel(string text, int y) =>
            new() { Text = text, Font = Theme.Heading, ForeColor = Theme.InkMuted, AutoSize = true, Location = new Point(22, y) };

        private FlatSlider AddRow(string label, int min, int max, int defaultValue, Func<int, string> format, ref int y)
        {
            Controls.Add(RowLabel(label, y));
            var value = new Label { ForeColor = Theme.Ink, AutoSize = false, Size = new Size(80, 20), Location = new Point(336, y), TextAlign = ContentAlignment.TopRight };
            var slider = new FlatSlider { Minimum = min, Maximum = max, Location = new Point(20, y + 22), Size = new Size(400, 28), BackColor = Theme.Window };
            slider.Scroll += (_, _) => value.Text = format(slider.Value);
            Controls.Add(value);
            Controls.Add(slider);
            _rows.Add((slider, value, format, defaultValue));
            y += 52;
            return slider;
        }

        /// <summary>Shows the pipeline's current values (defaults if not processed) and enables sliders only while processing.</summary>
        private void LoadValues()
        {
            var p = _pipeline;
            int[] values = p == null
                ? new[] { 100, 0, 0, 0, 0 }
                : new[] { p.VolumePercent, p.BassDb, p.MidDb, p.TrebleDb, p.PitchSemitones };
            for (int i = 0; i < _rows.Count; i++)
            {
                var row = _rows[i];
                row.Slider.Value = values[i];
                row.Value.Text = row.Format(values[i]);
                row.Slider.Enabled = p != null;
            }
            _hint.Visible = p == null;
        }

        private void ModeChanged()
        {
            if (_loading) return;
            var layout = (ChannelLayout)_mode.SelectedIndex;
            try
            {
                _pipeline = _setLayout(layout);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Couldn't process this app");
                _pipeline = _setLayout(ChannelLayout.Original); // make sure nothing half-started is left routed
                _loading = true;
                _mode.SelectedIndex = 0;
                _loading = false;
            }
            LoadValues();
        }

        private void Reset()
        {
            foreach (var row in _rows)
            {
                row.Slider.Value = row.Default;
                row.Value.Text = row.Format(row.Default);
            }
            _pipeline?.SetVolume(_volume.Value);
            _pipeline?.SetEq(0, 0, 0);
            _pipeline?.SetPitch(0);
        }
    }
}
