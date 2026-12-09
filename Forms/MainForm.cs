using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace MKei
{
    public sealed class MainForm : Form
    {
        /// <summary>Apps the user pinned (process names): shown as cards under "Pinned" while they have audio open. Saved per app as "Pinned".</summary>
        private readonly HashSet<string> _pinned = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>Windows components that own an audio session but aren't real sources; never listed.</summary>
        private static readonly HashSet<string> HiddenSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
        {
            "audiodg",       // Windows Audio Device Graph Isolation - the audio engine itself (effects/virtual surround)
            "textinputhost", // Windows Text Input Application - touch keyboard, emoji panel, clipboard history sounds
        };

        private const string SettingsKey = Reg.Root;
        private static string AppVersion => typeof(MainForm).Assembly.GetName().Version?.ToString(3) ?? "unknown";

        private readonly MMDeviceEnumerator _enumerator = new();
        private readonly Dictionary<uint, SourcePipeline> _pipelines = new();
        /// <summary>
        /// The one background timer: every 5 s, a light session check (no UI) that prunes exited apps,
        /// re-applies saved layouts and routed mics, and clears leftover routes. It only runs while
        /// there's something to do, otherwise it's off. The window's cards and lists never redraw on
        /// a timer - only when it opens, on Refresh, on a tab switch, or after a change.
        /// </summary>
        private readonly System.Windows.Forms.Timer _tick = new() { Interval = 1000 };
        private readonly Dictionary<uint, (string Name, string Display)> _processInfo = new(); // exe metadata cache while the window is open
        private readonly HashSet<string> _appsWithSavedLayout = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<uint> _autoApplyFailed = new(); // don't retry a failing app every tick
        /// <summary>
        /// Apps whose CABLE route may still be stored in Windows. Windows keeps a per-app route
        /// after the process exits, and it can only be cleared through a live process, so an app
        /// that exits (or MKei being killed) while processed would start silent next time. MKei
        /// clears it the next time it sees the app running. Persisted in the registry.
        /// </summary>
        private readonly HashSet<string> _leftoverRoutes = new(StringComparer.OrdinalIgnoreCase);
        private string? _lastSourcesSignature;

        // Tabs
        private const int SidebarWidth = 184;
        private readonly Panel _sidebar = new() { Location = new Point(0, 0), Size = new Size(SidebarWidth, 600), BackColor = Theme.Sidebar };
        private readonly PictureBox _mascot = new() { SizeMode = PictureBoxSizeMode.Normal, BackColor = Theme.Sidebar }; // images are pre-fitted to its exact size
        private Image? _mascotApps, _mascotMics; // fitted once per source change, not on every tab switch
        private readonly ToolTip _mascotCredit = new();
        private readonly ToolTip _tips = new();
        private bool _customApps, _customMics; // per page: is the user's own image showing (no theme credit then)
        private readonly Panel _appsPage = new() { Location = new Point(SidebarWidth, 40), Size = new Size(720, 556), BackColor = Theme.Window };
        private readonly Panel _micsPage = new() { Location = new Point(SidebarWidth, 40), Size = new Size(720, 556), BackColor = Theme.Window, Visible = false };
        private readonly RoundedButton _tabApps = new(), _tabMics = new();
        private bool MicsTab => _micsPage.Visible;

        // Microphones
        private readonly Panel _micCards = new();
        private readonly Label _micHint = new();
        private readonly Dictionary<string, MicPipeline> _mics = new();         // running: routed, testing, or open in the editor
        private readonly Dictionary<string, MicSettings> _micSettings = new();   // per device id, loaded on first use
        private readonly HashSet<string> _routedMicIds = new();                  // saved Routed=1, for the background check
        /// <summary>Mics whose routing failed: why, and when. Retried after MicRetryDelay instead of every tick (or never).</summary>
        private readonly Dictionary<string, (string Error, DateTime At)> _micFailed = new();
        private static readonly TimeSpan MicRetryDelay = TimeSpan.FromSeconds(15);
        private readonly Dictionary<string, Panel> _micMeters = new();
        private readonly System.Windows.Forms.Timer _micMeterTimer = new() { Interval = 50 };
        private string? _editingMicId;
        private MicEditor? _micEditor;
        private string? _micEditorStopped; // why the open editor's mic failed, shown once the editor has closed
        private string? _lastMicSignature;

        private readonly ScrollBox _cards = new(FlowDirection.LeftToRight) { Location = new Point(20, 30), Size = new Size(684, 194) };
        private readonly Label _noCards = new();
        private readonly ScrollBox _allList = new(FlowDirection.TopDown) { Location = new Point(1, 1), Size = new Size(678, 288) };
        private readonly ImageList _icons = new() { ImageSize = new Size(28, 28), ColorDepth = ColorDepth.Depth32Bit };
        private readonly RoundedButton _btnSettings = new();
        private readonly RoundedButton _btnMaster = new();
        private readonly Label _subtitle = new();
        private ToolStripMenuItem? _trayMaster;
        /// <summary>Non-null while the master switch is off: what was processed, to restore when it's turned back on.</summary>
        private List<SavedSource>? _savedWhileOff;
        private ContextMenuStrip? _settingsMenu;
        private NotifyIcon? _trayIcon;
        private bool _minimizeToTray = true;
        private bool _actuallyClosing;

        private sealed record AudioSource(uint Pid, string ProcessName, string DisplayName, bool Playing);
        private sealed record SavedSource(uint Pid, string Name, ChannelLayout Layout); // its volume/EQ/pitch are in the registry

        private bool _startInTray;

        /// <summary>Started by Windows autostart (<c>--tray</c>): stay in the tray instead of showing the window.</summary>
        protected override void SetVisibleCore(bool value)
        {
            if (_startInTray)
            {
                _startInTray = false;
                if (!IsHandleCreated) CreateHandle(); // pipelines report errors back through BeginInvoke
                ShowInTaskbar = false;
                value = false;
            }
            base.SetVisibleCore(value);
            if (value) KeepOnScreen();
        }

        /// <summary>
        /// A tray start creates the window hidden, so CenterScreen never runs and Windows picks a default spot,
        /// which can hang off a second monitor (as can a monitor being unplugged or rescaled). Whenever the
        /// window is shown and isn't fully inside a screen's work area, centre it on the screen under the cursor.
        /// </summary>
        private void KeepOnScreen()
        {
            if (WindowState != FormWindowState.Normal) return;
            if (Screen.AllScreens.Any(s => s.WorkingArea.Contains(Bounds))) return;
            var area = Screen.FromPoint(Cursor.Position).WorkingArea;
            Location = new Point(
                area.Left + Math.Max(0, (area.Width - Width) / 2),
                area.Top + Math.Max(0, (area.Height - Height) / 2));
        }

        public MainForm(bool startInTray = false)
        {
            _startInTray = startInTray;
            Text = "MKei";
            Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? SystemIcons.Application;
            ClientSize = new Size(SidebarWidth + 720, 600);
            FormBorderStyle = FormBorderStyle.FixedSingle;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Theme.Window;
            Font = Theme.Body;

            BuildSidebar();

            // Master-switch status line, above the page
            _subtitle.Font = Theme.BodySmall;
            _subtitle.AutoSize = true;
            _subtitle.Location = new Point(SidebarWidth + 22, 16);
            Controls.Add(_subtitle);
            Controls.Add(_appsPage);
            Controls.Add(_micsPage);

            _appsPage.Controls.Add(Heading("Pinned", 0));
            _cards.BackColor = Theme.Window;
            _appsPage.Controls.Add(_cards);
            _noCards.ForeColor = Theme.InkMuted;
            _noCards.AutoSize = true;
            _noCards.Location = new Point(24, 38);
            _appsPage.Controls.Add(_noCards);

            _appsPage.Controls.Add(Heading("All sources", 232));
            var listCard = new CardPanel { Location = new Point(20, 254), Size = new Size(680, 290) };
            _allList.BackColor = Theme.Window;
            listCard.Controls.Add(_allList);
            _appsPage.Controls.Add(listCard);
            BuildMicPage();
            ShowTab(mics: false);

            _tick.Tick += (_, _) => Tick();
            LoadSettings();
            LoadSavedApps();
            LoadRoutedMics();
            DeviceNames.WarmUp(); // reads every device name once in the background (~200 ms each)
            _micMeterTimer.Tick += (_, _) =>
            {
                foreach (var (id, fill) in _micMeters)
                    fill.Width = _mics.TryGetValue(id, out var mic) ? (int)(Math.Min(1f, mic.Level) * fill.Parent!.Width) : 0;
            };
            InitializeTrayIcon();
            UpdateMasterUi();
            UpdateTick();
        }

        /// <summary>A section header bar, like a forum's category bar.</summary>
        private static Label Heading(string text, int y) => new()
        {
            Text = text, Font = Theme.Heading, ForeColor = Theme.BarInk, BackColor = Theme.Bar,
            AutoSize = false, Size = new Size(680, 22), Location = new Point(20, y),
            TextAlign = ContentAlignment.MiddleLeft, Padding = new Padding(8, 0, 0, 0)
        };

        /// <summary>Left column: logo, page navigation, then the global actions, with the mascot below.</summary>
        private void BuildSidebar()
        {
            _sidebar.Paint += (_, e) =>
            {
                using var edge = new Pen(Theme.CardBorder);
                e.Graphics.DrawLine(edge, SidebarWidth - 1, 0, SidebarWidth - 1, _sidebar.Height);
            };
            _sidebar.Controls.Add(new Label { Text = "MKei", Font = Theme.Title, ForeColor = Theme.Ink, BackColor = Theme.Sidebar, AutoSize = true, Location = new Point(14, 12) });
            _sidebar.Controls.Add(new Label { Text = "per-app audio", Font = Theme.BodySmall, ForeColor = Theme.InkMuted, BackColor = Theme.Sidebar, AutoSize = true, Location = new Point(16, 40) });

            RoundedButton SideButton(RoundedButton b, string text, int y, ButtonVariant variant)
            {
                b.Text = text;
                b.Variant = variant;
                b.BackColor = Theme.Sidebar;
                b.Size = new Size(SidebarWidth - 28, 28);
                b.Location = new Point(14, y);
                _sidebar.Controls.Add(b);
                return b;
            }

            SideButton(_tabApps, "Apps", 68, ButtonVariant.Solid).Click += (_, _) => ShowTab(mics: false);
            SideButton(_tabMics, "Microphones", 100, ButtonVariant.Ghost).Click += (_, _) => ShowTab(mics: true);

            SideButton(_btnMaster, "All off", 148, ButtonVariant.Ghost).Click += (_, _) => SetMasterOff(!MasterOff);
            SideButton(new RoundedButton(), "Refresh", 180, ButtonVariant.Ghost).Click += (_, _) =>
            {
                RefreshSources();
                _lastMicSignature = null;
                if (MicsTab) RefreshMics();
            };
            SideButton(_btnSettings, "Settings", 212, ButtonVariant.Ghost).Click += (_, _) =>
            {
                _settingsMenu?.Dispose();
                _settingsMenu = CreateSettingsMenu(); // rebuilt each time so the theme list is current
                _settingsMenu.Show(_btnSettings, new Point(_btnSettings.Width, 0));
            };

            _mascot.Location = new Point(1, 252);
            _mascot.Size = new Size(SidebarWidth - 3, 600 - 252);
            _sidebar.Controls.Add(_mascot);
            Controls.Add(_sidebar);
            RebuildMascots();
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            WindowChrome.Apply(this, Theme.Window, Theme.Ink, Theme.CardBorder);
        }

        protected override void OnVisibleChanged(EventArgs e)
        {
            base.OnVisibleChanged(e);
            // Scan only while the window is up; hidden in the tray, MKei holds no list, cards or icons.
            if (Visible) RefreshSources();
            else ClearSources();
            if (Visible && MicsTab) RefreshMics();
            else ClearMicCards();
            UpdateTick();
            UpdateMicMeterTimer();
            // Shown by any route (tray menu, double-click, or launching MKei again): give it its taskbar button back.
            if (Visible && !ShowInTaskbar) ShowInTaskbar = true;
        }

        private void UpdateTick()
        {
            _tick.Enabled = _pipelines.Count > 0 || _appsWithSavedLayout.Count > 0 || _leftoverRoutes.Count > 0
                || _routedMicIds.Count > 0 || _mics.Count > 0;
        }

        private void Tick()
        {
            _tick.Interval = 5000; // the first tick comes after 1 s, so saved mics and layouts apply soon after startup
            // Background only - the window's cards and lists update when it opens, on Refresh, or after a change.
            PruneExitedApps();
            ApplySavedMics();

            if (_leftoverRoutes.Count == 0 && (MasterOff || _appsWithSavedLayout.Count == 0)) return;
            // Hidden: session list + process names only. No icons, no exe metadata, no UI.
            var apps = new List<(uint, string)>();
            foreach (uint pid in ScanPids().Keys)
            {
                if (_pipelines.ContainsKey(pid) || _autoApplyFailed.Contains(pid)) continue;
                try
                {
                    using var process = Process.GetProcessById((int)pid);
                    apps.Add((pid, process.ProcessName));
                }
                catch { } // exited
            }
            FixLeftoverRoutes(apps);
            ApplySavedLayouts(apps);
        }

        // ---------------- Sources ----------------

        /// <summary>
        /// Every process with an audio session on any active output device (processed apps
        /// have theirs on CABLE), except MKei itself. Only sees sessions open right now.
        /// </summary>
        private List<AudioSource> ScanSessions()
        {
            var result = new List<AudioSource>();
            foreach (var (pid, playing) in ScanPids())
            {
                if (!_processInfo.TryGetValue(pid, out var info))
                {
                    try
                    {
                        using var process = Process.GetProcessById((int)pid);
                        string name = process.ProcessName, display = name;
                        try
                        {
                            string file = process.MainModule!.FileName;
                            string? description = FileVersionInfo.GetVersionInfo(file).FileDescription;
                            if (!string.IsNullOrWhiteSpace(description)) display = description;
                            if (!_icons.Images.ContainsKey(name) && Icon.ExtractAssociatedIcon(file) is { } icon)
                                _icons.Images.Add(name, icon);
                        }
                        catch { } // elevated/protected process - keep the plain name, no icon
                        _processInfo[pid] = info = (name, display);
                    }
                    catch { continue; } // process exited
                }
                if (HiddenSystemProcesses.Contains(info.Name)) continue;
                result.Add(new AudioSource(pid, info.Name, info.Display, playing));
            }
            return result.OrderByDescending(s => s.Playing).ThenBy(s => s.DisplayName).ToList();
        }

        /// <summary>pid → whether any of its sessions is actively playing. Skips MKei itself.</summary>
        private Dictionary<uint, bool> ScanPids()
        {
            var found = new Dictionary<uint, bool>();
            _heardTwice.Clear();
            foreach (var device in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    bool cable = IsVirtualCable(DeviceNames.Of(device));
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        try
                        {
                            uint pid = sessions[i].GetProcessID;
                            if (pid == 0 || pid == Environment.ProcessId) continue;
                            bool playing = sessions[i].State == AudioSessionState.AudioSessionStateActive;
                            found[pid] = (found.TryGetValue(pid, out bool p) && p) || playing;
                            if (playing && !cable && _pipelines.ContainsKey(pid)) _heardTwice.Add(pid);
                        }
                        catch { } // session went away mid-scan
                    }
                }
                catch { } // device went away mid-scan
            }

            return found;
        }

        private void RefreshSources()
        {
            var sources = ScanSessions();
            var unprocessed = sources.Where(s => !_pipelines.ContainsKey(s.Pid)).Select(s => (s.Pid, s.ProcessName)).ToList();
            FixLeftoverRoutes(unprocessed);
            ApplySavedLayouts(unprocessed);

            string signature = string.Join("|", sources.Select(s => $"{s.Pid}:{s.Playing}:{LayoutText(s.Pid)}:{_pinned.Contains(s.ProcessName)}"));
            if (signature == _lastSourcesSignature) return; // nothing changed - skip the redraw
            _lastSourcesSignature = signature;

            _cards.Content.SuspendLayout();
            DisposeAll(_cards.Content.Controls);
            foreach (var s in sources.Where(s => _pinned.Contains(s.ProcessName)))
                _cards.Content.Controls.Add(MakeCard(s));
            _cards.Content.ResumeLayout();
            _noCards.Visible = _cards.Content.Controls.Count == 0;
            _cards.Visible = !_noCards.Visible; // the empty area would otherwise cover the hint
            _noCards.Text = _pinned.Count == 0
                ? "(´・ω・`)  Nothing pinned yet. Click \"Pin\" next to an app under All sources to keep it up here."
                : "(´・ω・`)  None of your pinned apps have audio open right now. Everything else is under All sources.";

            _allList.Content.SuspendLayout();
            DisposeAll(_allList.Content.Controls);
            for (int i = 0; i < sources.Count; i++)
                _allList.Content.Controls.Add(MakeRow(sources[i], i));
            _allList.Content.ResumeLayout();
        }

        private static void DisposeAll(Control.ControlCollection controls)
        {
            for (int i = controls.Count - 1; i >= 0; i--)
                controls[i].Dispose();
        }

        private void TogglePin(string processName)
        {
            bool pin = _pinned.Add(processName);
            if (!pin) _pinned.Remove(processName);
            Reg.Set(AppKey(processName), ("Pinned", pin ? 1 : 0));
            _lastSourcesSignature = null;
            RefreshSources();
        }

        private void ClearSources()
        {
            DisposeAll(_cards.Content.Controls);
            DisposeAll(_allList.Content.Controls);
            _icons.Images.Clear();
            _processInfo.Clear();
            _lastSourcesSignature = null;
        }

        private string LayoutText(uint pid) =>
            !_pipelines.TryGetValue(pid, out var p) ? "Original"
            : _heardTwice.Contains(pid) ? "Heard twice: restart it"
            : SourceEditor.LayoutNames[(int)p.Layout];

        /// <summary>
        /// Processed apps that still play on a real device, so they're heard twice (original + processed). Moving an
        /// app to the cable only works for apps that follow Windows' per-app device; games like Fortnite pick their
        /// device once at launch. Windows remembers the route, so restarting the app fixes it. Filled by ScanPids.
        /// </summary>
        private readonly HashSet<uint> _heardTwice = new();

        private Control MakeCard(AudioSource s)
        {
            bool processed = _pipelines.ContainsKey(s.Pid);
            var card = new CardPanel { Size = new Size(214, 84), Margin = new Padding(0, 0, 10, 10), Padding = Padding.Empty, Cursor = Cursors.Hand };
            var icon = new PictureBox
            {
                Image = _icons.Images.ContainsKey(s.ProcessName) ? _icons.Images[s.ProcessName] : null,
                SizeMode = PictureBoxSizeMode.Zoom, Location = new Point(14, 16), Size = new Size(28, 28), BackColor = Theme.Card
            };
            var name = new Label
            {
                Text = s.DisplayName, Font = Theme.Heading, ForeColor = Theme.Ink, BackColor = Theme.Card,
                AutoEllipsis = true, Location = new Point(52, 14), Size = new Size(134, 22)
            };
            var unpin = new Label
            {
                Text = "\u00D7", Font = Theme.Heading, ForeColor = Theme.InkFaint, BackColor = Theme.Card, Cursor = Cursors.Hand,
                TextAlign = ContentAlignment.MiddleCenter, Location = new Point(188, 6), Size = new Size(20, 20),
            };
            unpin.Click += (_, _) => TogglePin(s.ProcessName);
            _tips.SetToolTip(unpin, "Unpin");
            var state = new Label
            {
                Text = _heardTwice.Contains(s.Pid) ? LayoutText(s.Pid) : $"{LayoutText(s.Pid)}, {(s.Playing ? "playing" : "idle")}",
                Font = Theme.BodySmall, ForeColor = processed ? Theme.Good : Theme.InkMuted, BackColor = Theme.Card,
                Location = new Point(52, 40), Size = new Size(150, 20)
            };
            card.Controls.AddRange(new Control[] { icon, name, state, unpin });
            foreach (Control c in new Control[] { card, icon, name, state })
                c.Click += (_, _) => Edit(s);
            return card;
        }

        /// <summary>One line of All sources: click to edit; the "Pin" area pins it to the cards above.</summary>
        private Control MakeRow(AudioSource s, int index)
        {
            var row = new SourceRow { Size = new Size(_allList.ContentWidth, 34) };
            Rectangle PinRect() => new(row.Width - 206, 0, 60, row.Height);
            row.Paint += (_, e) =>
            {
                var g = e.Graphics;
                var bounds = row.ClientRectangle;
                bool processed = _pipelines.ContainsKey(s.Pid), pinned = _pinned.Contains(s.ProcessName);
                using (var back = new SolidBrush(row.Hover ? Theme.SageTint : index % 2 == 0 ? Theme.Card : Theme.Window))
                    g.FillRectangle(back, bounds);

                var iconRect = new Rectangle(8, (bounds.Height - 24) / 2, 24, 24);
                if (_icons.Images.ContainsKey(s.ProcessName))
                    g.DrawImage(_icons.Images[s.ProcessName]!, iconRect);

                var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding;
                TextRenderer.DrawText(g, s.DisplayName, Theme.Body, new Rectangle(iconRect.Right + 12, 0, PinRect().X - iconRect.Right - 20, bounds.Height),
                    Theme.Ink, flags | TextFormatFlags.Left);
                TextRenderer.DrawText(g, pinned ? "Pinned" : "Pin", Theme.BodySmall, PinRect(), pinned ? Theme.Sage : Theme.InkFaint,
                    flags | TextFormatFlags.HorizontalCenter);
                TextRenderer.DrawText(g, processed ? LayoutText(s.Pid) : s.Playing ? "Playing" : "Idle", Theme.BodySmall,
                    new Rectangle(bounds.Right - 140, 0, 128, bounds.Height), processed ? Theme.Good : Theme.InkFaint, flags | TextFormatFlags.Right);
            };
            row.MouseClick += (_, e) =>
            {
                if (PinRect().Contains(e.Location)) TogglePin(s.ProcessName);
                else Edit(s);
            };
            return row;
        }

        private sealed class SourceRow : Control
        {
            public bool Hover { get; private set; }

            public SourceRow()
            {
                SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
                Margin = Padding.Empty;
                Cursor = Cursors.Hand;
            }

            protected override void OnMouseEnter(EventArgs e) { Hover = true; Invalidate(); base.OnMouseEnter(e); }
            protected override void OnMouseLeave(EventArgs e) { Hover = false; Invalidate(); base.OnMouseLeave(e); }
        }

        // ---------------- Processing ----------------

        private void Edit(AudioSource s)
        {
            if (!AudioPolicyConfig.IsSupported)
            {
                MessageBox.Show(
                    $"Per-app processing needs Windows 11 (build 21390 or later). This PC is on build {Environment.OSVersion.Version.Build}.",
                    "Unsupported Windows build");
                return;
            }

            if (MasterOff)
            {
                if (MessageBox.Show(this, "Processing is switched off, so every app plays normally. Turn it back on?",
                        "Processing is off", MessageBoxButtons.YesNo) != DialogResult.Yes)
                    return;
                SetMasterOff(false);
            }

            _pipelines.TryGetValue(s.Pid, out var pipeline);
            using (var editor = new SourceEditor(s.DisplayName, pipeline, layout =>
                   {
                       bool isNew = !_pipelines.ContainsKey(s.Pid);
                       var p = SetLayout(s.Pid, layout);
                       SaveAppLayout(s.ProcessName, layout);
                       if (p != null && isNew) LoadAppSettings(s.ProcessName, p); // the editor then shows these values
                       return p;
                   }))
                editor.ShowDialog(this);
            if (_pipelines.TryGetValue(s.Pid, out var processed))
                SaveAppSettings(s.ProcessName, processed);
            RefreshSources();
            if (_heardTwice.Contains(s.Pid))
                MessageBox.Show(this,
                    $"{s.DisplayName} is still playing on your speakers or headphones as well, so you hear it twice.\n\n" +
                    "Some apps, most games included, choose their sound device only when they start. Restart " +
                    $"{s.DisplayName} while MKei is running: Windows remembers MKei's setting, so it will start on the processed sound only.",
                    "Restart this app", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        /// <summary>Per-app volume/EQ/pitch, keyed by process name so it survives restarts of MKei and of the app.</summary>
        private static string AppKey(string processName) => $@"{SettingsKey}\Apps\{processName}";

        private static void SaveAppSettings(string processName, SourcePipeline p) =>
            Reg.Set(AppKey(processName), ("Volume", p.VolumePercent), ("Bass", p.BassDb), ("Mid", p.MidDb),
                ("Treble", p.TrebleDb), ("Pitch", p.PitchSemitones));

        /// <summary>One pass over the saved apps: which have a layout to re-apply, and which may have a leftover CABLE route.</summary>
        private void LoadSavedApps()
        {
            try
            {
                using var apps = Registry.CurrentUser.OpenSubKey($@"{SettingsKey}\Apps");
                foreach (string name in apps?.GetSubKeyNames() ?? Array.Empty<string>())
                {
                    if (LoadSavedLayout(name) != ChannelLayout.Original) _appsWithSavedLayout.Add(name);
                    if (Reg.Int(AppKey(name), "LeftoverRoute", 0) != 0) _leftoverRoutes.Add(name);
                    if (Reg.Int(AppKey(name), "Pinned", 0) != 0) _pinned.Add(name);
                }
            }
            catch { }
        }

        private static ChannelLayout LoadSavedLayout(string processName)
        {
            int value = Reg.Int(AppKey(processName), "Layout", 0);
            return Enum.IsDefined(typeof(ChannelLayout), value) ? (ChannelLayout)value : ChannelLayout.Original;
        }

        private void SaveAppLayout(string processName, ChannelLayout layout)
        {
            Reg.Set(AppKey(processName), ("Layout", (int)layout));
            if (layout == ChannelLayout.Original) _appsWithSavedLayout.Remove(processName);
            else _appsWithSavedLayout.Add(processName);
            UpdateTick();
        }

        private static bool IsAlive(uint pid)
        {
            try { using var p = Process.GetProcessById((int)pid); return !p.HasExited; }
            catch { return false; }
        }

        private void SetLeftoverRoute(string processName, bool leftover)
        {
            if (leftover ? !_leftoverRoutes.Add(processName) : !_leftoverRoutes.Remove(processName)) return; // no change
            Reg.Set(AppKey(processName), ("LeftoverRoute", leftover ? 1 : 0));
            UpdateTick();
        }

        /// <summary>Gives running apps with a leftover CABLE route their normal output back, unless a saved layout is about to process them again.</summary>
        private void FixLeftoverRoutes(IEnumerable<(uint Pid, string Name)> unprocessedApps)
        {
            if (_leftoverRoutes.Count == 0) return;
            foreach (var (pid, name) in unprocessedApps)
            {
                if (!_leftoverRoutes.Contains(name)) continue;
                if (!MasterOff && _appsWithSavedLayout.Contains(name) && !_autoApplyFailed.Contains(pid)) continue; // re-processed instead
                try
                {
                    AudioPolicyConfig.ClearAppDevice(pid);
                    SetLeftoverRoute(name, false);
                }
                catch { } // try again next tick
            }
        }

        /// <summary>Starts processing (saved layout + settings) for any of these apps that has a saved layout. Skipped while the master switch is off.</summary>
        private void ApplySavedLayouts(IEnumerable<(uint Pid, string Name)> apps)
        {
            if (MasterOff || _appsWithSavedLayout.Count == 0) return;
            foreach (var (pid, name) in apps.ToList())
            {
                if (!_appsWithSavedLayout.Contains(name) || _pipelines.ContainsKey(pid) || _autoApplyFailed.Contains(pid)) continue;
                try
                {
                    var p = SetLayout(pid, LoadSavedLayout(name))!;
                    LoadAppSettings(name, p);
                }
                catch { _autoApplyFailed.Add(pid); } // e.g. no session to route yet, or app is protected
            }
        }

        private static void LoadAppSettings(string processName, SourcePipeline p)
        {
            int Get(string name, int fallback, int min, int max) => Math.Clamp(Reg.Int(AppKey(processName), name, fallback), min, max);
            p.SetVolume(Get("Volume", 100, 0, 150));
            p.SetEq(Get("Bass", 0, -12, 12), Get("Mid", 0, -12, 12), Get("Treble", 0, -12, 12));
            p.SetPitch(Get("Pitch", 0, -12, 12));
        }

        /// <summary>Starts, switches or (for Original) stops processing for one app. Throws if processing can't start.</summary>
        private SourcePipeline? SetLayout(uint pid, ChannelLayout layout)
        {
            _pipelines.TryGetValue(pid, out var pipeline);
            if (layout == ChannelLayout.Original)
            {
                StopProcessing(pid);
                return null;
            }
            if (pipeline != null)
            {
                pipeline.SetLayout(layout);
                return pipeline;
            }

            var cable = FindAppHoldingSpot() ?? throw new InvalidOperationException(
                "VB-CABLE isn't installed or is disabled. MKei sends the app's original audio there so you only hear the processed version.");

            pipeline = new SourcePipeline(pid, layout, cable.ID);
            pipeline.Failed += ex => BeginInvoke(() =>
            {
                _autoApplyFailed.Add(pid);
                StopProcessing(pid);
                if (Visible) RefreshSources();
            });
            _pipelines[pid] = pipeline;
            SetLeftoverRoute(pipeline.ProcessName, true); // until it's cleared from a live process
            UpdateTick();
            return pipeline;
        }

        private void StopProcessing(uint pid)
        {
            if (!_pipelines.Remove(pid, out var pipeline)) return;
            bool alive = IsAlive(pid);
            pipeline.Dispose(); // also gives the app back its normal output device, if it's still running
            if (alive && !_pipelines.Values.Any(p => p.ProcessName.Equals(pipeline.ProcessName, StringComparison.OrdinalIgnoreCase)))
                SetLeftoverRoute(pipeline.ProcessName, false);
            UpdateTick();
        }

        private bool MasterOff => _savedWhileOff != null;

        /// <summary>
        /// Master switch. Off: stops every pipeline (each app gets its normal output back) but
        /// remembers its settings. On: re-applies them to the apps that are still running.
        /// </summary>
        private void SetMasterOff(bool off)
        {
            if (off == MasterOff) return;
            if (off)
            {
                _savedWhileOff = _pipelines.Values.Select(p => new SavedSource(p.ProcessId, p.ProcessName, p.Layout)).ToList();
                foreach (var p in _pipelines.Values) SaveAppSettings(p.ProcessName, p);
                foreach (uint pid in _pipelines.Keys.ToList())
                    StopProcessing(pid);
                foreach (var (id, mic) in _mics.ToList())
                {
                    mic.SetRouted(null); // MicSettings.Routed stays set, so Turn on brings it back
                    ReleaseMicIfIdle(id);
                }
            }
            else
            {
                _micFailed.Clear();
                var saved = _savedWhileOff!;
                _savedWhileOff = null;
                foreach (var s in saved)
                {
                    try { LoadAppSettings(s.Name, SetLayout(s.Pid, s.Layout)!); }
                    catch { } // app exited or can't be processed any more - it just stays Original
                }
            }
            UpdateMasterUi();
            if (!off) ApplySavedMics();
            _lastMicSignature = null;
            if (Visible) RefreshSources();
            if (Visible && MicsTab) RefreshMics();
        }

        private void UpdateMasterUi()
        {
            _btnMaster.Text = MasterOff ? "Turn on" : "All off";
            _btnMaster.Variant = MasterOff ? ButtonVariant.Solid : ButtonVariant.Ghost;
            _btnMaster.Invalidate();
            _subtitle.Text = MasterOff
                ? "Processing is off - every app plays normally. Turn on restores your settings."
                : "Click an app to change its channel layout, EQ, pitch and volume.";
            _subtitle.ForeColor = MasterOff ? Theme.Sage : Theme.InkMuted;
            if (_trayMaster != null) _trayMaster.Checked = MasterOff;
        }

        /// <summary>Drops pipelines whose app has exited. Only runs while something is being processed.</summary>
        private void PruneExitedApps()
        {
            foreach (uint pid in _pipelines.Keys.ToList())
            {
                if (!IsAlive(pid)) StopProcessing(pid);
            }
        }

        // ---------------- Tabs ----------------

        private void ShowTab(bool mics)
        {
            _appsPage.Visible = !mics;
            _micsPage.Visible = mics;
            _mascot.Image = mics ? _mascotMics : _mascotApps;
            _mascot.Visible = _mascot.Image != null;
            UpdateMascotCredit();
            _tabApps.Variant = mics ? ButtonVariant.Ghost : ButtonVariant.Solid;
            _tabMics.Variant = mics ? ButtonVariant.Solid : ButtonVariant.Ghost;
            _tabApps.Invalidate();
            _tabMics.Invalidate();
            _lastMicSignature = null;
            if (mics && Visible) RefreshMics();
            else ClearMicCards();
            UpdateMicMeterTimer();
        }

        // ---------------- Microphones ----------------

        private void BuildMicPage()
        {
            _micsPage.Controls.Add(Heading("Microphones", 0));
            _micsPage.Controls.Add(new Label
            {
                Text = "Up to 2 microphones. Each one keeps its own settings.",
                Font = Theme.BodySmall, ForeColor = Theme.InkMuted, AutoSize = true, Location = new Point(22, 30)
            });
            _micCards.Location = new Point(20, 52);
            _micCards.Size = new Size(684, 300);
            _micCards.BackColor = Theme.Window;
            _micsPage.Controls.Add(_micCards);
            _micHint.Location = new Point(24, 356);
            _micHint.Size = new Size(670, 100);
            _micHint.ForeColor = Theme.InkMuted;
            _micsPage.Controls.Add(_micHint);
        }

        private static bool IsVirtualCable(string name) =>
            name.Contains("CABLE", StringComparison.OrdinalIgnoreCase) || name.Contains("VB-Audio", StringComparison.OrdinalIgnoreCase);

        private MicSettings MicSettingsFor(string id) =>
            _micSettings.TryGetValue(id, out var s) ? s : _micSettings[id] = MicSettings.Load(id);

        private MMDevice? FindRender(string namePrefix) =>
            _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
                .FirstOrDefault(d => DeviceNames.Of(d).StartsWith(namePrefix, StringComparison.OrdinalIgnoreCase));

        // Two virtual cables are needed: one silent spot to park processed apps, one virtual mic. They must
        // differ, or parked app audio would leak into the mic. Free setup: VB-CABLE + VB-Audio's Hi-Fi Cable.

        /// <summary>Where processed apps' own audio is parked: Hi-Fi Cable if installed (leaving VB-CABLE free for the mic), else VB-CABLE.</summary>
        private MMDevice? FindAppHoldingSpot() => FindRender("Hi-Fi Cable Input") ?? FindRender("CABLE Input");

        /// <summary>
        /// The virtual mic's playback side: CABLE-A (VB-CABLE A+B) if installed, else VB-CABLE - but only when
        /// apps are parked on Hi-Fi Cable instead. Null means routing a mic would leak app audio, so it's blocked.
        /// </summary>
        private MMDevice? FindVirtualMicInput() =>
            FindRender("CABLE-A Input") ?? (FindRender("Hi-Fi Cable Input") != null ? FindRender("CABLE Input") : null);

        /// <summary>The recording device other apps pick as their microphone.</summary>
        private static string VirtualMicName(MMDevice input) =>
            DeviceNames.Of(input).StartsWith("CABLE-A", StringComparison.OrdinalIgnoreCase) ? "CABLE-A Output" : "CABLE Output";

        private const string NeedSecondCable =
            "To route a microphone, MKei needs a second virtual cable. Install VB-Audio's free Hi-Fi Cable " +
            "(vb-audio.com/Cable → \"HiFiCableAsioBridgeSetup\", run as administrator) and restart Windows. " +
            "MKei then parks apps on Hi-Fi Cable and makes \"CABLE Output\" your virtual mic.";

        /// <summary>Real microphones, at most 2: running/routed ones first, then the default mic, then the rest.</summary>
        private List<MMDevice> ListMics()
        {
            string? defaultId = null;
            try
            {
                if (_enumerator.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Communications))
                    defaultId = _enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications).ID;
            }
            catch { }
            return _enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active)
                .Where(d => !IsVirtualCable(DeviceNames.Of(d)))
                .OrderByDescending(d => _mics.ContainsKey(d.ID) || _routedMicIds.Contains(d.ID))
                .ThenByDescending(d => d.ID == defaultId)
                .Take(2)
                .ToList();
        }

        private void LoadRoutedMics()
        {
            try
            {
                using var mics = Registry.CurrentUser.OpenSubKey($@"{SettingsKey}\Mics");
                foreach (string id in mics?.GetSubKeyNames() ?? Array.Empty<string>())
                    if (MicSettingsFor(id).Routed) _routedMicIds.Add(id);
            }
            catch { }
        }

        private void RefreshMics()
        {
            var mics = ListMics();
            var virtualMic = FindVirtualMicInput();
            string signature = $"{virtualMic?.ID}|{MasterOff}|" + string.Join("|", mics.Select(m =>
                _mics.TryGetValue(m.ID, out var p) ? $"{m.ID}:{p.Routed}:{p.Monitoring}" : m.ID));
            if (signature == _lastMicSignature) return; // nothing changed - skip the redraw
            _lastMicSignature = signature;

            ClearMicCards();
            int y = 0;
            foreach (var m in mics)
            {
                var card = MakeMicCard(m);
                card.Location = new Point(0, y);
                _micCards.Controls.Add(card);
                y += 148;
            }
            _micHint.Text = mics.Count == 0
                ? "No microphones found."
                : virtualMic != null
                    ? $"Routed microphones go to the virtual mic \"{VirtualMicName(virtualMic)}\" - pick it as your microphone in Discord, OBS or games. One microphone can be routed at a time."
                    : NeedSecondCable + " Testing and settings work without it.";
            UpdateMicMeterTimer();
        }

        private void ClearMicCards()
        {
            for (int i = _micCards.Controls.Count - 1; i >= 0; i--)
                _micCards.Controls[i].Dispose();
            _micMeters.Clear();
            _lastMicSignature = null;
        }

        private Control MakeMicCard(MMDevice m)
        {
            string id = m.ID;
            var s = MicSettingsFor(id);
            _mics.TryGetValue(id, out var p);
            bool routed = p?.Routed == true, testing = p?.Monitoring == true;

            var card = new CardPanel { Size = new Size(680, 136), Padding = Padding.Empty };
            string state = routed ? "Routed to the virtual mic"
                : s.Routed && MasterOff ? "Routing paused - processing is off"
                : s.Routed && _micFailed.TryGetValue(id, out var failure) ? $"Couldn't route ({failure.Error}) - retrying"
                : "Not routed";
            var track = new Panel { BackColor = Theme.TrackOff, Location = new Point(18, 64), Size = new Size(300, 8) };
            var fill = new Panel { BackColor = Theme.Good, Size = new Size(0, 8) };
            track.Controls.Add(fill);
            _micMeters[id] = fill;

            var value = new Label { Text = $"{s.Volume}%", ForeColor = Theme.Ink, BackColor = Theme.Card, AutoSize = false, Size = new Size(54, 20), Location = new Point(398, 92) };
            var slider = new FlatSlider { Minimum = 0, Maximum = 200, Location = new Point(90, 86), Size = new Size(300, 28), BackColor = Theme.Card };
            slider.Value = s.Volume;
            slider.Scroll += (_, _) => { s.Volume = slider.Value; value.Text = $"{slider.Value}%"; };
            slider.MouseUp += (_, _) => s.Save(id);

            var route = new RoundedButton
            {
                Text = routed ? "Routed to virtual mic" : "Route to virtual mic",
                Variant = routed ? ButtonVariant.Solid : ButtonVariant.Ghost,
                Size = new Size(190, 32), Location = new Point(472, 12)
            };
            route.Click += (_, _) => ToggleMicRoute(m);
            var test = new RoundedButton
            {
                Text = testing ? "Stop test" : "Test (hear yourself)",
                Variant = testing ? ButtonVariant.Solid : ButtonVariant.Ghost,
                Size = new Size(190, 32), Location = new Point(472, 52)
            };
            test.Click += (_, _) => ToggleMicTest(m);
            var settings = new RoundedButton { Text = "Settings", Variant = ButtonVariant.Ghost, Size = new Size(190, 32), Location = new Point(472, 92) };
            settings.Click += (_, _) => EditMic(m);

            card.Controls.AddRange(new Control[]
            {
                new Label { Text = DeviceNames.Of(m), Font = Theme.Heading, ForeColor = Theme.Ink, BackColor = Theme.Card, AutoEllipsis = true, Location = new Point(18, 14), Size = new Size(440, 22) },
                new Label { Text = state + (testing ? ", testing" : ""), Font = Theme.BodySmall, ForeColor = routed ? Theme.Good : Theme.InkMuted, BackColor = Theme.Card, AutoEllipsis = true, Location = new Point(18, 38), Size = new Size(440, 18) },
                track,
                new Label { Text = "Volume", Font = Theme.Heading, ForeColor = Theme.InkMuted, BackColor = Theme.Card, AutoSize = true, Location = new Point(18, 90) },
                slider, value, route, test, settings,
            });
            return card;
        }

        private void UpdateMicMeterTimer() => _micMeterTimer.Enabled = Visible && MicsTab && _mics.Count > 0;

        private MicPipeline EnsureMic(MMDevice m)
        {
            if (_mics.TryGetValue(m.ID, out var p)) return p;
            string id = m.ID;
            p = new MicPipeline(m, MicSettingsFor(id));
            p.Failed += ex => BeginInvoke(() =>
            {
                if (!_mics.TryGetValue(id, out var current) || current != p) return; // an older pipeline, already replaced
                _micFailed[id] = (ex.Message, DateTime.Now);
                // The open Settings window edits this pipeline, which is about to be shut down: close it first
                // (EditMic then saves the settings and tells the user once the window is gone).
                if (_editingMicId == id && _micEditor is { IsDisposed: false })
                {
                    _micEditorStopped = ex.Message;
                    _micEditor.Close();
                }
                StopMic(id);
                if (Visible && MicsTab) RefreshMics();
            });
            _mics[id] = p;
            UpdateTick();
            UpdateMicMeterTimer();
            return p;
        }

        private void StopMic(string id)
        {
            if (_mics.Remove(id, out var p)) p.Dispose();
            _lastMicSignature = null;
            UpdateTick();
            UpdateMicMeterTimer();
        }

        /// <summary>Stops capturing a mic nobody needs any more (not routed, not testing, not in the editor).</summary>
        private void ReleaseMicIfIdle(string id)
        {
            if (_mics.TryGetValue(id, out var p) && !p.Routed && !p.Monitoring && _editingMicId != id)
                StopMic(id);
        }

        private void ToggleMicRoute(MMDevice m)
        {
            string id = m.ID;
            var s = MicSettingsFor(id);
            if (!s.Routed && MasterOff)
            {
                if (MessageBox.Show(this, "Processing is switched off. Turn it back on?", "Processing is off", MessageBoxButtons.YesNo) != DialogResult.Yes)
                    return;
                SetMasterOff(false);
            }
            if (s.Routed)
                UnrouteMic(id);
            else
            {
                // The virtual mic is held exclusively (see MicPipeline.Output), so only one mic can feed it: switch over.
                foreach (string other in _routedMicIds.Where(o => o != id).ToList()) UnrouteMic(other);
                try
                {
                    var virtualMic = FindVirtualMicInput() ?? throw new InvalidOperationException(NeedSecondCable);
                    EnsureMic(m).SetRouted(virtualMic);
                    s.Routed = true;
                    s.Save(id);
                    _routedMicIds.Add(id);
                    _micFailed.Remove(id);
                }
                catch (Exception ex)
                {
                    ReleaseMicIfIdle(id);
                    MessageBox.Show(this, ex.Message, "Couldn't route this microphone");
                }
            }
            _lastMicSignature = null;
            RefreshMics();
            UpdateTick();
        }

        private void UnrouteMic(string id)
        {
            var s = MicSettingsFor(id);
            s.Routed = false;
            s.Save(id);
            _routedMicIds.Remove(id);
            _micFailed.Remove(id);
            if (_mics.TryGetValue(id, out var p)) p.SetRouted(null);
            ReleaseMicIfIdle(id);
        }

        private void ToggleMicTest(MMDevice m)
        {
            try
            {
                var p = EnsureMic(m);
                p.SetMonitoring(!p.Monitoring);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Couldn't test this microphone");
            }
            ReleaseMicIfIdle(m.ID);
            _lastMicSignature = null;
            RefreshMics();
        }

        private void EditMic(MMDevice m)
        {
            MicPipeline p;
            try { p = EnsureMic(m); }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Couldn't open this microphone");
                return;
            }
            _editingMicId = m.ID;
            using (var editor = new MicEditor(DeviceNames.Of(m), p))
            {
                _micEditor = editor;
                editor.ShowDialog(this);
            }
            _micEditor = null;
            _editingMicId = null;
            p.SaveSettings(); // includes each plugin's current state (or, if the mic failed meanwhile, the states it last had)
            if (_micEditorStopped is string reason)
            {
                _micEditorStopped = null;
                MessageBox.Show(this, $"The microphone stopped working ({reason}), so its settings window was closed. Your settings were saved.",
                    "Microphone stopped", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            ReleaseMicIfIdle(m.ID);
            _lastMicSignature = null;
            if (MicsTab) RefreshMics();
        }

        /// <summary>
        /// Re-routes the mic saved as routed when it isn't running (startup, replugged, processing turned back on,
        /// or its stream died). A failure is retried after MicRetryDelay. Free when the routed mic is already running.
        /// </summary>
        private void ApplySavedMics()
        {
            if (MasterOff || _routedMicIds.Count == 0) return;
            if (_mics.Values.Any(p => p.Routed)) return; // only one mic can feed the virtual mic

            foreach (var m in ListMics())
            {
                if (!_routedMicIds.Contains(m.ID)) continue;
                if (_micFailed.TryGetValue(m.ID, out var failure) && DateTime.Now - failure.At < MicRetryDelay) continue;
                try
                {
                    var virtualMic = FindVirtualMicInput() ?? throw new InvalidOperationException("no virtual mic cable found");
                    EnsureMic(m).SetRouted(virtualMic);
                    _micFailed.Remove(m.ID);
                }
                catch (Exception ex)
                {
                    _micFailed[m.ID] = (ex.Message, DateTime.Now);
                    ReleaseMicIfIdle(m.ID);
                }
                _lastMicSignature = null;
                if (Visible && MicsTab) RefreshMics();
                return;
            }
        }

        // ---------------- Tray + settings ----------------

        private void InitializeTrayIcon()
        {
            var trayMenu = new ContextMenuStrip();
            trayMenu.Items.Add("Open", null, (_, _) => RestoreFromTray());
            _trayMaster = new ToolStripMenuItem("Processing off", null, (_, _) => SetMasterOff(!MasterOff));
            trayMenu.Items.Add(_trayMaster);
            trayMenu.Items.Add("Exit", null, (_, _) =>
            {
                _actuallyClosing = true;
                _trayIcon!.Visible = false;
                Close();
            });
            _trayIcon = new NotifyIcon { Icon = Icon, Text = "MKei", Visible = true, ContextMenuStrip = trayMenu };
            _trayIcon.DoubleClick += (_, _) => RestoreFromTray();
        }

        private void RestoreFromTray()
        {
            Show();
            WindowState = FormWindowState.Normal;
            KeepOnScreen();
            ShowInTaskbar = true;
            Activate();
        }

        // ---------------- Mascot ----------------

        /// <summary>Custom mascots live in the user's profile, so they survive restarts and updates to the exe.</summary>
        private static string CustomMascotFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "MKei", "Mascot");

        private enum MascotPage { Apps, Mics }

        private static string FileStem(MascotPage page) => page == MascotPage.Apps ? "apps" : "mics";

        /// <summary>The page's own upload, if any.</summary>
        private static string? CustomMascotPath(MascotPage page)
        {
            try
            {
                return Directory.Exists(CustomMascotFolder)
                    ? Directory.GetFiles(CustomMascotFolder, FileStem(page) + ".*").FirstOrDefault()
                    : null;
            }
            catch { return null; }
        }

        /// <summary>Settings → Mascot → Apps page / Microphones page: upload your own image, or go back to the theme's.</summary>
        private ToolStripMenuItem CreateMascotMenu()
        {
            var mascot = new ToolStripMenuItem("Mascot");
            foreach (var (page, label) in new[] { (MascotPage.Apps, "Apps page"), (MascotPage.Mics, "Microphones page") })
            {
                var item = new ToolStripMenuItem(label);
                item.DropDownItems.Add("Upload image…", null, (_, _) => UploadMascot(page));
                item.DropDownItems.Add(new ToolStripMenuItem("Use the theme's", null, (_, _) => ResetMascot(page))
                {
                    Enabled = CustomMascotPath(page) != null
                });
                mascot.DropDownItems.Add(item);
            }
            return mascot;
        }

        private void UploadMascot(MascotPage page)
        {
            using var dialog = new OpenFileDialog
            {
                Title = page == MascotPage.Apps ? "Choose a mascot for the Apps page" : "Choose a mascot for the Microphones page",
                Filter = "Images (*.png;*.jpg;*.jpeg;*.gif;*.bmp)|*.png;*.jpg;*.jpeg;*.gif;*.bmp",
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                if (new FileInfo(dialog.FileName).Length > 25 * 1024 * 1024)
                    throw new InvalidOperationException("That image is over 25 MB. Choose a smaller one.");
                using (LoadImageUnlocked(dialog.FileName)) { } // proves it's an image Windows can read before replacing anything

                Directory.CreateDirectory(CustomMascotFolder);
                foreach (var old in Directory.GetFiles(CustomMascotFolder, FileStem(page) + ".*")) File.Delete(old);
                File.Copy(dialog.FileName, Path.Combine(CustomMascotFolder, FileStem(page) + Path.GetExtension(dialog.FileName).ToLowerInvariant()));
                RebuildMascots();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Couldn't use that image");
            }
        }

        private void ResetMascot(MascotPage page)
        {
            try
            {
                foreach (var old in Directory.GetFiles(CustomMascotFolder, FileStem(page) + ".*")) File.Delete(old);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Couldn't remove the custom mascot");
            }
            RebuildMascots();
        }

        /// <summary>Reads an image without keeping the file locked (so it can be replaced or deleted later).</summary>
        private static Image LoadImageUnlocked(string path)
        {
            using var stream = new MemoryStream(File.ReadAllBytes(path));
            using var image = Image.FromStream(stream);
            return new Bitmap(image);
        }

        private static Image? LoadCustomMascot(MascotPage page)
        {
            if (CustomMascotPath(page) is not string path) return null;
            try { return LoadImageUnlocked(path); }
            catch { return null; } // unreadable now - fall back to the theme's
        }

        /// <summary>Fits each page's mascot (your upload, else the theme's) to the mascot slot, once.</summary>
        private void RebuildMascots()
        {
            var oldApps = _mascotApps;
            var oldMics = _mascotMics;
            Size box = _mascot.ClientSize;
            using (var apps = LoadCustomMascot(MascotPage.Apps))
            using (var mics = LoadCustomMascot(MascotPage.Mics))
            {
                _customApps = apps != null;
                _customMics = mics != null;
                _mascotApps = FitMascot(apps ?? Theme.MascotApps, box);
                _mascotMics = FitMascot(mics ?? Theme.MascotMics ?? Theme.MascotApps, box);
            }
            _mascot.Image = MicsTab ? _mascotMics : _mascotApps;
            _mascot.Visible = _mascot.Image != null;
            UpdateMascotCredit();
            oldApps?.Dispose();
            oldMics?.Dispose();
        }

        /// <summary>Hover credit for the mascot shown (from the theme's --mascot-*-credit); none for your own upload.</summary>
        private void UpdateMascotCredit()
        {
            string? credit = MicsTab
                ? (_customMics ? null : Theme.MascotMics != null ? Theme.MascotMicsCredit : Theme.MascotAppsCredit)
                : (_customApps ? null : Theme.MascotAppsCredit);
            _mascotCredit.SetToolTip(_mascot, credit ?? "");
        }

        /// <summary>
        /// Scales the whole image into the box (never cropped, never enlarged), standing at the bottom,
        /// resampled once at high quality to the exact displayed size. Pictures with an opaque background
        /// get a thin frame, like a forum avatar; cut-outs with transparency float on the sidebar.
        /// </summary>
        internal static Image? FitMascot(Image? source, Size box)
        {
            if (source == null || box.Width <= 0 || box.Height <= 0) return null;
            var bitmap = source as Bitmap ?? new Bitmap(source);
            bool framed = new[] { (0, 0), (bitmap.Width - 1, 0), (0, bitmap.Height - 1), (bitmap.Width - 1, bitmap.Height - 1) }
                .All(c => bitmap.GetPixel(c.Item1, c.Item2).A == 255);
            if (bitmap != source) bitmap.Dispose();

            const int margin = 10, pad = 4; // frame inset from the sidebar edges, and picture inset inside the frame
            int room = framed ? margin + pad : 0;
            double scale = Math.Min(1.0, Math.Min((box.Width - 2.0 * room) / source.Width, (box.Height - 2.0 * room) / source.Height));
            int w = Math.Max(1, (int)Math.Round(source.Width * scale)), h = Math.Max(1, (int)Math.Round(source.Height * scale));
            var dest = new Rectangle((box.Width - w) / 2, box.Height - h - room, w, h);

            var fitted = new Bitmap(box.Width, box.Height);
            using var g = Graphics.FromImage(fitted);
            if (framed)
            {
                var frame = Rectangle.Inflate(dest, pad, pad);
                using (var fill = new SolidBrush(Theme.Card)) g.FillRectangle(fill, frame);
                using (var edge = new Pen(Theme.CardBorder)) g.DrawRectangle(edge, frame.X, frame.Y, frame.Width - 1, frame.Height - 1);
            }
            Theme.DrawResampled(g, source, dest);
            return fitted;
        }

        /// <summary>Settings → Theme: built-ins, imported themes, import a .css, open the themes folder.</summary>
        private ToolStripMenuItem CreateThemeMenu()
        {
            var theme = new ToolStripMenuItem("Theme");
            string current = Theme.Saved;
            void Add(string label, string themeRef) =>
                theme.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => SwitchTheme(themeRef))
                {
                    Checked = string.Equals(current, themeRef, StringComparison.OrdinalIgnoreCase)
                });

            foreach (var name in Theme.BuiltIn) Add(name, "builtin:" + name);
            var imported = Theme.Imported();
            if (imported.Count > 0) theme.DropDownItems.Add(new ToolStripSeparator());
            foreach (var (name, path) in imported) Add(name, path);
            theme.DropDownItems.Add(new ToolStripSeparator());
            theme.DropDownItems.Add("Import theme file…", null, (_, _) => ImportTheme());
            theme.DropDownItems.Add("Open themes folder", null, (_, _) => OpenFolder(Theme.ThemesFolder));
            return theme;
        }

        /// <summary>
        /// Opens a folder in File Explorer. Launches explorer.exe with the path: shell-opening the folder path
        /// itself silently did nothing from MKei on this PC.
        /// </summary>
        private void OpenFolder(string folder)
        {
            try
            {
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{folder}\"") { UseShellExecute = false });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"{ex.Message}\n\nThe folder is: {folder}", "Couldn't open the folder");
            }
        }

        private void ImportTheme()
        {
            using var dialog = new OpenFileDialog
            {
                Title = "Import an MKei theme",
                Filter = "Theme files (*.css)|*.css",
            };
            if (dialog.ShowDialog(this) != DialogResult.OK) return;
            try
            {
                SwitchTheme(Theme.Import(dialog.FileName));
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Couldn't import that theme");
            }
        }

        /// <summary>Saves the theme choice and offers to restart, since the window is built from the theme at startup.</summary>
        private void SwitchTheme(string themeRef)
        {
            Theme.Saved = themeRef;
            if (MessageBox.Show(this, "MKei restarts to apply the theme. Restart now?", "Theme", MessageBoxButtons.YesNo) != DialogResult.Yes)
                return;
            // The new copy waits for this one to exit (and hand routes back) before taking the single-instance lock.
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!, $"--after {Environment.ProcessId}") { UseShellExecute = false });
            _actuallyClosing = true;
            _trayIcon!.Visible = false;
            Close();
        }

        /// <summary>Where Stereo and Mono apps play. 5.1/7.1 always use the Windows default (e.g. a virtual 7.1 headset device).</summary>
        private ToolStripMenuItem CreateStereoOutputMenu()
        {
            var menu = new ToolStripMenuItem("Stereo and mono apps play on");
            string? chosen = SourcePipeline.StereoOutputId;
            void Add(string label, string? id) =>
                menu.DropDownItems.Add(new ToolStripMenuItem(label, null, (_, _) => SetStereoOutput(id)) { Checked = id == chosen });
            Add("Windows default output", null);
            foreach (var d in _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                if (!IsVirtualCable(DeviceNames.Of(d))) Add(DeviceNames.Of(d), d.ID);
            return menu;
        }

        private void SetStereoOutput(string? deviceId)
        {
            SourcePipeline.StereoOutputId = deviceId;
            foreach (var (pid, p) in _pipelines.ToList())
            {
                if (p.Layout is not (ChannelLayout.Stereo or ChannelLayout.Mono)) continue;
                try { p.SetLayout(p.Layout, reopen: true); }
                catch (Exception ex)
                {
                    StopProcessing(pid);
                    MessageBox.Show(this, ex.Message, $"Couldn't move {p.ProcessName}");
                }
            }
            if (Visible) RefreshSources();
        }

        private ContextMenuStrip CreateSettingsMenu()
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add(new ToolStripLabel("When the window is closed"));
            var minimize = new ToolStripMenuItem("Minimize to system tray");
            var close = new ToolStripMenuItem("Fully close MKei");
            minimize.Click += (_, _) => { _minimizeToTray = true; SaveSettings(); };
            close.Click += (_, _) => { _minimizeToTray = false; SaveSettings(); };
            menu.Items.Add(minimize);
            menu.Items.Add(close);
            menu.Items.Add(new ToolStripSeparator());
            var autostart = new ToolStripMenuItem("Start with Windows (in the tray)");
            autostart.Click += (_, _) => SetAutostart(!IsAutostartOn());
            menu.Items.Add(autostart);
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add(CreateStereoOutputMenu());
            menu.Items.Add(CreateThemeMenu());
            menu.Items.Add(CreateMascotMenu());
            menu.Items.Add(new ToolStripSeparator());
            menu.Items.Add("Check for updates…", null, (_, _) => CheckForUpdates());
            menu.Items.Add(new ToolStripLabel($"Version {AppVersion}") { ForeColor = Theme.InkFaint });
            menu.Opening += (_, _) =>
            {
                minimize.Checked = _minimizeToTray;
                close.Checked = !_minimizeToTray;
                autostart.Checked = IsAutostartOn();
            };
            return menu;
        }

        // ---------------- Updates ----------------
        // Asks GitHub for the latest release; if it's newer, offers to download its Setup exe, run it and close MKei.

        // The repository moved from heyimnotkei/mkei, which GitHub hides from signed-out visitors (every request 404s).
        private const string Repo = "keibuildsthings/mkei", RepoUrl = "https://github.com/" + Repo;
        private static readonly HttpClient Http = new() { DefaultRequestHeaders = { { "User-Agent", "MKei-update-check" } } };

        /// <summary>True when a release tag like "v4.1.0" is newer than <paramref name="current"/> (compared as major.minor.build).</summary>
        internal static bool IsNewerRelease(string tag, Version current)
        {
            static Version Three(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
            return Version.TryParse(tag.TrimStart('v', 'V'), out var latest) && Three(latest) > Three(current);
        }

        private async void CheckForUpdates()
        {
            string tag, setupUrl;
            try
            {
                using var doc = JsonDocument.Parse(await Http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest"));
                tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "";
                setupUrl = doc.RootElement.GetProperty("assets").EnumerateArray()
                    .Select(a => a.GetProperty("browser_download_url").GetString() ?? "")
                    .FirstOrDefault(u => u.EndsWith("Setup.exe", StringComparison.OrdinalIgnoreCase)) ?? "";
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"MKei could not check for updates. Please check your internet connection and try again later.\n\n{ex.Message}", "Check for updates");
                return;
            }

            if (!IsNewerRelease(tag, typeof(MainForm).Assembly.GetName().Version ?? new Version(0, 0)))
            {
                MessageBox.Show(this, $"You are using the latest version of MKei ({AppVersion}).", "Check for updates");
                return;
            }

            var update = new TaskDialogButton("Update now") { AllowCloseDialog = false, Enabled = setupUrl != "" };
            var notNow = new TaskDialogButton("Not now");
            var page = new TaskDialogPage
            {
                Caption = "Check for updates",
                Heading = $"MKei {tag.TrimStart('v', 'V')} is available",
                Text = $"You are using version {AppVersion}. Click Update now to download the MKei Setup Wizard, which will guide you " +
                       "through the update. MKei will close so it can be updated; your settings are preserved." +
                       $"\n\n<a href=\"{RepoUrl}\">{RepoUrl}</a>",
                EnableLinks = true,
                Buttons = { update, notNow },
            };
            page.LinkClicked += (_, e) => Process.Start(new ProcessStartInfo(e.LinkHref) { UseShellExecute = true });

            string? installer = null;
            var cancel = new CancellationTokenSource(); // not disposed: a cancelled download may still touch its token
            update.Click += async (_, _) =>
            {
                update.Enabled = false;
                try
                {
                    string path = Path.Combine(Path.GetTempPath(), "MKei update", Path.GetFileName(new Uri(setupUrl).LocalPath));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var response = await Http.GetAsync(setupUrl, HttpCompletionOption.ResponseHeadersRead, cancel.Token);
                    response.EnsureSuccessStatusCode();
                    long total = response.Content.Headers.ContentLength ?? 0, done = 0;
                    int shown = -1;
                    await using (var source = await response.Content.ReadAsStreamAsync(cancel.Token))
                    await using (var file = File.Create(path))
                    {
                        var buffer = new byte[81920];
                        for (int n; (n = await source.ReadAsync(buffer, cancel.Token)) > 0;)
                        {
                            await file.WriteAsync(buffer.AsMemory(0, n), cancel.Token);
                            done += n;
                            int percent = total > 0 ? (int)(done * 100 / total) : 0;
                            if (percent != shown) page.Text = $"Downloading the MKei Setup Wizard… {shown = percent}%";
                        }
                    }
                    installer = path;
                    notNow.PerformClick(); // closes the dialog; the installer starts below
                }
                catch (OperationCanceledException) { } // dialog closed mid-download
                catch (Exception ex)
                {
                    page.Text = $"The download could not be completed: {ex.Message}\n\n<a href=\"{RepoUrl}/releases/latest\">Download the update manually</a>";
                    update.Enabled = true;
                }
            };

            TaskDialog.ShowDialog(this, page);
            cancel.Cancel();
            if (installer == null) return;
            try
            {
                Process.Start(new ProcessStartInfo(installer) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "The MKei Setup Wizard could not be started");
                return;
            }
            // Same exit as a theme restart: hands every app back its normal output so setup can replace the exe.
            _actuallyClosing = true;
            _trayIcon!.Visible = false;
            Close();
        }

        // ---------------- Autostart ----------------
        // The Windows "Run" entry is the only place this setting lives, so it's off unless the user turns it on.

        private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private static string AutostartCommand => $"\"{Environment.ProcessPath}\" --tray";

        private static bool IsAutostartOn()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey);
                return key?.GetValue("MKei") is string;
            }
            catch { return false; }
        }

        private void SetAutostart(bool on)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (on) key.SetValue("MKei", AutostartCommand);
                else key.DeleteValue("MKei", throwOnMissingValue: false);
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Couldn't change Start with Windows");
            }
        }

        /// <summary>
        /// Release builds get a new file name each build, so a Run entry from an older build would
        /// start the old exe. If autostart is on, point it at whichever exe is running now.
        /// </summary>
        private static void RetargetAutostart()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
                if (key?.GetValue("MKei") is string current && current != AutostartCommand)
                    key.SetValue("MKei", AutostartCommand);
            }
            catch { }
        }

        private void LoadSettings()
        {
            RetargetAutostart();
            _minimizeToTray = Reg.Int(SettingsKey, "MinimizeToTray", 1) != 0;
        }

        private void SaveSettings() => Reg.Set(SettingsKey, ("MinimizeToTray", _minimizeToTray ? 1 : 0));

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_actuallyClosing && _minimizeToTray && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                ShowInTaskbar = false;
                _trayIcon?.ShowBalloonTip(2000, "MKei", _pipelines.Count > 0
                    ? $"Still processing {_pipelines.Count} app(s) from the system tray."
                    : "Still running in the system tray.", ToolTipIcon.Info);
                return;
            }

            foreach (uint pid in _pipelines.Keys.ToList())
                StopProcessing(pid); // hands every app back its normal output before exit
            foreach (var mic in _mics.Values) mic.Dispose();
            _mics.Clear();
            _micMeterTimer.Dispose();
            _trayIcon?.Dispose();
            _settingsMenu?.Dispose();
            _tick.Dispose();
            base.OnFormClosing(e);
        }
    }
}
