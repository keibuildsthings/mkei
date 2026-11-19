using System;
using System.Collections.Generic;
using System.Drawing;
using System.Windows.Forms;

namespace MKei
{
    /// <summary>
    /// Microphone tools: volume, noise suppression (RNNoise), noise gate, bass/mid/treble, a
    /// one-knob compressor, voice pitch and echo, plus a live level meter and "hear yourself".
    /// Edits <see cref="MicSettings"/> in place; the running pipeline reads it live.
    /// </summary>
    public sealed class MicEditor : Form
    {
        private readonly MicPipeline _pipeline;
        private readonly MicSettings _s;
        private readonly Panel _meterFill = new() { BackColor = Theme.Sage, Size = new Size(0, 8) };
        private readonly RoundedButton _test = new();
        private readonly System.Windows.Forms.Timer _meterTimer = new() { Interval = 50 };
        private readonly List<(FlatSlider Slider, Label Value, Func<int, string> Format, Func<int> Get)> _rows = new();

        public MicEditor(string micName, MicPipeline pipeline)
        {
            _pipeline = pipeline;
            _s = pipeline.Settings;

            Text = micName;
            ClientSize = new Size(440, 690);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = MinimizeBox = false;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            BackColor = Theme.Window;
            ForeColor = Theme.Ink;
            Font = Theme.Body;
            HandleCreated += (_, _) => WindowChrome.Apply(this, Theme.Window, Theme.Ink, Theme.CardBorder);

            Controls.Add(new Label { Text = micName, Font = Theme.Title, AutoSize = false, AutoEllipsis = true, Size = new Size(396, 26), Location = new Point(22, 16) });

            var meterTrack = new Panel { BackColor = Theme.TrackOff, Location = new Point(24, 56), Size = new Size(240, 8) };
            meterTrack.Controls.Add(_meterFill);
            Controls.Add(meterTrack);
            _meterTimer.Tick += (_, _) => _meterFill.Width = (int)(Math.Min(1f, _pipeline.Level) * meterTrack.Width);
            _meterTimer.Start();

            _test.BackColor = Theme.Window;
            _test.Size = new Size(140, 30);
            _test.Location = new Point(276, 45);
            _test.Click += (_, _) => { _pipeline.SetMonitoring(!_pipeline.Monitoring); UpdateTestButton(); };
            Controls.Add(_test);
            UpdateTestButton();
            Controls.Add(new Label
            {
                Text = "Test lets you hear yourself - use headphones to avoid feedback.",
                Font = Theme.BodySmall, ForeColor = Theme.InkFaint, AutoSize = true, Location = new Point(24, 80)
            });

            int y = 110;
            AddRow("Volume", 0, 200, v => $"{v}%", () => _s.Volume, v => _s.Volume = v, ref y);
            AddRow("Noise suppression", 0, 100, v => v == 0 ? "Off" : $"{v}%", () => _s.Suppression, v => _s.Suppression = v, ref y);
            AddRow("Noise gate", 0, 100, v => v == 0 ? "Off" : $"{-70 + v * 0.45f:0} dB", () => _s.Gate, v => _s.Gate = v, ref y);
            AddRow("Bass", -12, 12, Db, () => _s.Bass, v => _s.Bass = v, ref y);
            AddRow("Mid", -12, 12, Db, () => _s.Mid, v => _s.Mid = v, ref y);
            AddRow("Treble", -12, 12, Db, () => _s.Treble, v => _s.Treble = v, ref y);
            AddRow("Level out my voice", 0, 100, v => v == 0 ? "Off" : $"{v}%", () => _s.Compressor, v => _s.Compressor = v, ref y);
            AddRow("Voice pitch", -12, 12, v => v == 0 ? "0 st" : $"{v:+0;-0} st", () => _s.Pitch, v => _s.Pitch = v, ref y);
            AddRow("Echo", 0, 100, v => v == 0 ? "Off" : $"{v}%", () => _s.Echo, v => _s.Echo = v, ref y);

            Controls.Add(new Label
            {
                Text = "Noise suppression: RNNoise (Xiph.Org / Mozilla, BSD-3-Clause).",
                Font = Theme.BodySmall, ForeColor = Theme.InkFaint, AutoSize = true, Location = new Point(24, y + 2)
            });

            var reset = new RoundedButton { Text = "Reset", Variant = ButtonVariant.Ghost, BackColor = Theme.Window, Size = new Size(96, 34), Location = new Point(212, y + 30) };
            reset.Click += (_, _) =>
            {
                _s.ResetTools();
                foreach (var row in _rows)
                {
                    row.Slider.Value = row.Get();
                    row.Value.Text = row.Format(row.Get());
                }
            };
            var done = new RoundedButton { Text = "Done", BackColor = Theme.Window, Size = new Size(96, 34), Location = new Point(320, y + 30), DialogResult = DialogResult.OK };
            Controls.Add(reset);
            Controls.Add(done);
            AcceptButton = done;
        }

        private static string Db(int v) => v == 0 ? "0 dB" : $"{v:+0;-0} dB";

        private void UpdateTestButton()
        {
            _test.Text = _pipeline.Monitoring ? "Stop test" : "Test (hear yourself)";
            _test.Variant = _pipeline.Monitoring ? ButtonVariant.Solid : ButtonVariant.Ghost;
            _test.Invalidate();
        }

        private void AddRow(string label, int min, int max, Func<int, string> format, Func<int> get, Action<int> set, ref int y)
        {
            Controls.Add(new Label { Text = label, Font = Theme.Heading, ForeColor = Theme.InkMuted, AutoSize = true, Location = new Point(22, y) });
            var value = new Label { ForeColor = Theme.Ink, AutoSize = false, Size = new Size(80, 20), Location = new Point(336, y), TextAlign = ContentAlignment.TopRight, Text = format(get()) };
            var slider = new FlatSlider { Minimum = min, Maximum = max, Location = new Point(20, y + 22), Size = new Size(400, 28), BackColor = Theme.Window };
            slider.Value = get();
            slider.Scroll += (_, _) => { set(slider.Value); value.Text = format(slider.Value); };
            Controls.Add(value);
            Controls.Add(slider);
            _rows.Add((slider, value, format, get));
            y += 52;
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            _meterTimer.Dispose();
            base.OnFormClosed(e);
        }
    }
}
