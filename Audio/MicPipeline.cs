using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MKei
{
    /// <summary>A VST3 plugin in a mic's chain: where it is, and its saved state (opaque bytes from the plugin).</summary>
    public sealed record PluginSlot(string Path, byte[]? ComponentState, byte[]? ControllerState);

    /// <summary>A microphone's tool settings, saved per device under HKCU\Software\MKei\Mics\&lt;device id&gt;.</summary>
    public sealed class MicSettings
    {
        public int Gain;              // -12..+24 dB input gain, before every other tool
        public int Volume = 100;      // 0-200 % output level, after every other tool
        public int Suppression;       // 0-100 % of RNNoise mixed in (0 = off)
        public int Gate;              // 0 = off, 1-100 → threshold -70..-25 dB
        public int Bass, Mid, Treble; // ±12 dB
        public int Compressor;        // 0-100, "level out my voice"
        public int Pitch;             // ±12 semitones
        public int Echo;              // 0-100
        public bool Routed;           // send to the virtual mic
        public List<PluginSlot> Plugins = new(); // VST3 chain, after the compressor

        /// <summary>Every tool's saved name, range and default: shared by the registry, Reset, and voice filter files.</summary>
        public static readonly (string Name, int Min, int Max, int Default)[] Tools =
        {
            ("Gain", -12, 24, 0), ("Volume", 0, 200, 100), ("Suppression", 0, 100, 0), ("Gate", 0, 100, 0),
            ("Bass", -12, 12, 0), ("Mid", -12, 12, 0), ("Treble", -12, 12, 0), ("Compressor", 0, 100, 0),
            ("Pitch", -12, 12, 0), ("Echo", 0, 100, 0),
        };

        public int Get(string tool) => tool switch
        {
            "Gain" => Gain, "Volume" => Volume, "Suppression" => Suppression, "Gate" => Gate, "Bass" => Bass, "Mid" => Mid,
            "Treble" => Treble, "Compressor" => Compressor, "Pitch" => Pitch, "Echo" => Echo,
            _ => throw new ArgumentException(tool),
        };

        /// <summary>Sets a tool, clamped to its range. Unknown names are ignored (newer voice filter files).</summary>
        public void Set(string tool, int value)
        {
            var range = Array.Find(Tools, t => t.Name == tool);
            if (range.Name == null) return;
            value = Math.Clamp(value, range.Min, range.Max);
            switch (tool)
            {
                case "Gain": Gain = value; break;
                case "Volume": Volume = value; break;
                case "Suppression": Suppression = value; break;
                case "Gate": Gate = value; break;
                case "Bass": Bass = value; break;
                case "Mid": Mid = value; break;
                case "Treble": Treble = value; break;
                case "Compressor": Compressor = value; break;
                case "Pitch": Pitch = value; break;
                case "Echo": Echo = value; break;
            }
        }

        private static string Key(string deviceId) => $@"{Reg.Root}\Mics\{deviceId}";

        public static MicSettings Load(string deviceId)
        {
            var s = new MicSettings { Routed = Reg.Int(Key(deviceId), "Routed", 0) == 1 };
            foreach (var t in Tools) s.Set(t.Name, Reg.Int(Key(deviceId), t.Name, t.Default));
            string plugins = Key(deviceId) + @"\Plugins";
            for (int i = 0; Reg.Get(plugins, $"{i}") is string path; i++)
                s.Plugins.Add(new PluginSlot(path, Reg.Get(plugins, $"{i}.component") as byte[], Reg.Get(plugins, $"{i}.controller") as byte[]));
            return s;
        }

        public void Save(string deviceId)
        {
            var values = new List<(string, object)>(Tools.Select(t => (t.Name, (object)Get(t.Name)))) { ("Routed", Routed ? 1 : 0) };
            Reg.Set(Key(deviceId), values.ToArray());
            string plugins = Key(deviceId) + @"\Plugins";
            Reg.DeleteTree(plugins);
            for (int i = 0; i < Plugins.Count; i++)
                Reg.Set(plugins, ($"{i}", Plugins[i].Path), ($"{i}.component", Plugins[i].ComponentState!), ($"{i}.controller", Plugins[i].ControllerState!));
        }

        /// <summary>Back to defaults for every built-in tool; routing and plugins are left as they are.</summary>
        public void ResetTools()
        {
            foreach (var t in Tools) Set(t.Name, t.Default);
        }
    }

    /// <summary>RNNoise (Xiph.Org / Mozilla, BSD-3-Clause), from the YellowDogMan.RRNoise.NET package's native rnnoise.dll.</summary>
    internal static class RnNoise
    {
        public const int FrameSize = 480; // 10 ms at 48 kHz, mono, samples scaled like 16-bit PCM

        [DllImport("rnnoise")] public static extern IntPtr rnnoise_create(IntPtr model);
        [DllImport("rnnoise")] public static extern void rnnoise_destroy(IntPtr state);
        [DllImport("rnnoise")] public static extern float rnnoise_process_frame(IntPtr state, float[] output, float[] input);
    }

    /// <summary>
    /// The microphone tool chain on 48 kHz mono float, in order: volume → noise suppression →
    /// noise gate → bass/mid/treble → compressor → pitch → echo → hard limit. Every tool at its
    /// default is skipped, so an untouched mic costs almost nothing. Settings are read live.
    /// </summary>
    internal sealed class MicEffects : IDisposable
    {
        public const int Rate = 48000;

        private readonly Equalizer _eq = new(null, 1);
        private readonly BufferedWaveProvider _pitchIn = new(WaveFormat.CreateIeeeFloatWaveFormat(Rate, 1)) { BufferDuration = TimeSpan.FromSeconds(1), DiscardOnBufferOverflow = true };
        private readonly SmbPitchShiftingSampleProvider _pitch;
        private int _pitchApplied;
        private byte[] _pitchBytes = Array.Empty<byte>();

        private IntPtr _rnnoise;
        private readonly float[] _frameIn = new float[RnNoise.FrameSize], _wetOut = new float[RnNoise.FrameSize], _dryOut = new float[RnNoise.FrameSize];
        private int _fill;

        private float _gateEnv, _gateGain = 1, _compEnv;
        private readonly float[] _echo = new float[Rate * 3 / 10]; // 300 ms
        private int _echoPos;

        public MicEffects() => _pitch = new SmbPitchShiftingSampleProvider(_pitchIn.ToSampleProvider());

        /// <summary>Loaded VST3 plugins, run after the compressor. Replaced as a whole (under the pipeline's lock).</summary>
        public Vst3Plugin[] Plugins = Array.Empty<Vst3Plugin>();

        public void Process(float[] x, int n, MicSettings s)
        {
            if (s.Gain != 0) Scale(x, n, MathF.Pow(10, s.Gain / 20f));

            if (s.Suppression > 0) Denoise(x, n, s.Suppression / 100f);
            if (s.Gate > 0) Gate(x, n, -70f + s.Gate * 0.45f);

            _eq.Set(s.Bass, s.Mid, s.Treble);
            _eq.Process(x.AsSpan(0, n));

            if (s.Compressor > 0) Compress(x, n, s.Compressor / 100f);
            if (Plugins.Length > 0)
            {
                foreach (var plugin in Plugins) plugin.Process(x, n);
                // A misbehaving plugin can output NaN/infinity, which would stick in the pitch and echo buffers for good.
                for (int i = 0; i < n; i++) if (!float.IsFinite(x[i])) x[i] = 0;
            }
            if (s.Pitch != 0) PitchShift(x, n, s.Pitch);
            if (s.Echo > 0) Echo(x, n, s.Echo / 100f);
            if (s.Volume != 100) Scale(x, n, s.Volume / 100f);

            // ponytail: hard clip as the safety limiter; a look-ahead limiter if clipping is ever audible
            for (int i = 0; i < n; i++) x[i] = Math.Clamp(x[i], -1f, 1f);
        }

        private static void Scale(float[] x, int n, float factor)
        {
            for (int i = 0; i < n; i++) x[i] *= factor;
        }

        /// <summary>RNNoise works on fixed 480-sample frames, so the output runs exactly one frame (10 ms) behind.</summary>
        private void Denoise(float[] x, int n, float wet)
        {
            if (_rnnoise == IntPtr.Zero) _rnnoise = RnNoise.rnnoise_create(IntPtr.Zero);
            for (int i = 0; i < n; i++)
            {
                _frameIn[_fill] = x[i] * 32768f;
                x[i] = (_wetOut[_fill] * wet + _dryOut[_fill] * (1 - wet)) / 32768f;
                if (++_fill == RnNoise.FrameSize)
                {
                    RnNoise.rnnoise_process_frame(_rnnoise, _wetOut, _frameIn);
                    Array.Copy(_frameIn, _dryOut, RnNoise.FrameSize);
                    _fill = 0;
                }
            }
        }

        /// <summary>Opens in ~2 ms when the level passes the threshold, closes over ~50 ms when it drops below.</summary>
        private void Gate(float[] x, int n, float thresholdDb)
        {
            float threshold = MathF.Pow(10, thresholdDb / 20);
            for (int i = 0; i < n; i++)
            {
                _gateEnv = Math.Max(Math.Abs(x[i]), _gateEnv * 0.9995f);
                float target = _gateEnv > threshold ? 1f : 0f;
                _gateGain += (target - _gateGain) * (target > _gateGain ? 0.01f : 0.0005f);
                x[i] *= _gateGain;
            }
        }

        /// <summary>One "amount" knob: 0 → off, 100 → threshold -36 dB, 6:1, with automatic make-up gain.</summary>
        private void Compress(float[] x, int n, float amount)
        {
            float thresholdDb = -12 - 24 * amount;
            float ratio = 1 + 5 * amount;
            float makeupDb = -thresholdDb * (1 - 1 / ratio) * 0.5f;
            for (int i = 0; i < n; i++)
            {
                _compEnv = Math.Max(Math.Abs(x[i]), _compEnv * 0.9993f);
                float overDb = 20 * MathF.Log10(_compEnv + 1e-9f) - thresholdDb;
                float reductionDb = overDb > 0 ? overDb * (1 - 1 / ratio) : 0;
                x[i] *= MathF.Pow(10, (makeupDb - reductionDb) / 20);
            }
        }

        private void PitchShift(float[] x, int n, int semitones)
        {
            if (_pitchApplied != semitones)
            {
                _pitch.PitchFactor = MathF.Pow(2, semitones / 12f);
                _pitchApplied = semitones;
            }
            if (_pitchBytes.Length < n * 4) _pitchBytes = new byte[n * 4];
            Buffer.BlockCopy(x, 0, _pitchBytes, 0, n * 4);
            _pitchIn.AddSamples(_pitchBytes, 0, n * 4);
            _pitch.Read(x, 0, n);
        }

        private void Echo(float[] x, int n, float amount)
        {
            float mix = amount * 0.5f, feedback = amount * 0.4f;
            for (int i = 0; i < n; i++)
            {
                float delayed = _echo[_echoPos];
                _echo[_echoPos] = x[i] + delayed * feedback;
                x[i] += delayed * mix;
                if (++_echoPos == _echo.Length) _echoPos = 0;
            }
        }

        public void Dispose()
        {
            if (_rnnoise != IntPtr.Zero) RnNoise.rnnoise_destroy(_rnnoise);
            _rnnoise = IntPtr.Zero;
        }

        /// <summary>Runs with <c>MKei.exe --selfcheck</c>.</summary>
        internal static void SelfCheck()
        {
            using var fx = new MicEffects();
            var s = new MicSettings();
            float[] x = { 0.1f, -0.2f, 0.3f };
            fx.Process(x, 3, s);
            Trace.Assert(x[0] == 0.1f && x[1] == -0.2f && x[2] == 0.3f, "untouched mic passes through unchanged");

            s.Volume = 200;
            fx.Process(x, 3, s);
            Trace.Assert(x[0] == 0.2f && x[2] == 0.6f, "volume 200% doubles");

            s.Volume = 100;
            s.Gain = 6;
            fx.Process(x, 3, s);
            Trace.Assert(Math.Abs(x[0] - 0.2f * 1.9953f) < 1e-4, "gain +6 dB is x1.995");
            s.Gain = 0;

            var loaded = MicSettings.Load(@"selfcheck-no-such-mic");
            Trace.Assert(loaded.Volume == 100 && loaded.Gain == 0 && loaded.Plugins.Count == 0, "a mic with no saved settings gets the defaults");
            loaded.Set("Gain", 99);
            Trace.Assert(loaded.Gain == 24, "tool values are clamped to their range");

            s.Suppression = 100;
            var frame = new float[RnNoise.FrameSize * 2];
            Array.Fill(frame, 0.05f);
            fx.Process(frame, frame.Length, s); // also proves rnnoise.dll loads
            Trace.Assert(frame[0] == 0f && frame[RnNoise.FrameSize - 1] == 0f, "noise suppression runs one frame behind");

            using var echoFx = new MicEffects();
            var echo = new MicSettings { Echo = 100 };
            var impulse = new float[Rate * 3 / 10 + 1];
            impulse[0] = 1f;
            echoFx.Process(impulse, impulse.Length, echo);
            Trace.Assert(impulse[^1] == 0.5f, "echo repeats after 300 ms at half level");

            Trace.Assert(VoiceFilter.LocalPath(@"\\server\share\x.vst3") == null && VoiceFilter.LocalPath("//server/share/x.vst3") == null
                && VoiceFilter.LocalPath(@"\\?\UNC\server\share\x.vst3") == null && VoiceFilter.LocalPath(@"plugins\x.vst3") == null
                && VoiceFilter.LocalPath(@"C:\VST\x.vst3") == @"C:\VST\x.vst3", "voice filters never reach for network or relative plugin paths");
        }
    }

    /// <summary>
    /// One microphone, captured in shared mode and run through <see cref="MicEffects"/>. The result
    /// goes to up to two outputs: the virtual mic (VB-CABLE A, for Discord/OBS/games) and "hear
    /// yourself" (the default output device). Capture only runs while this object exists, which
    /// MainForm limits to mics that are routed, being tested, or open in the editor.
    /// </summary>
    public sealed class MicPipeline : IDisposable
    {
        public string DeviceId { get; }
        public MicSettings Settings { get; }
        /// <summary>Decaying peak of the processed signal, 0-1, for level meters.</summary>
        public float Level { get; private set; }
        public bool Routed => _cable != null;
        public bool Monitoring => _monitor != null;

        /// <summary>Raised on the capture thread if capture dies (e.g. the mic was unplugged).</summary>
        public event Action<Exception>? Failed;

        private readonly WasapiCapture _capture;
        private readonly int _inChannels;
        private readonly WdlResampler? _resampler;
        private readonly MicEffects _fx = new();
        private readonly object _lock = new();
        private Output? _cable, _monitor;
        private float[] _mono = Array.Empty<float>(), _resampled = Array.Empty<float>();
        private bool _disposed, _pluginsReleased;

        public MicPipeline(MMDevice mic, MicSettings settings)
        {
            DeviceId = mic.ID;
            Settings = settings;
            // 100 ms of headroom so a slow effects pass (pitch, RNNoise) can't make Windows overwrite mic audio.
            // Event-driven capture still delivers each ~10 ms packet as it arrives, so this adds no delay.
            _capture = new WasapiCapture(mic, true, 100);
            var format = _capture.WaveFormat;
            // ponytail: assumes the shared-mode mix format is 32-bit float, which Windows has used since Vista
            if (format.BitsPerSample != 32)
                throw new NotSupportedException($"{mic.FriendlyName} uses an unsupported format ({format}).");
            _inChannels = format.Channels;
            if (format.SampleRate != MicEffects.Rate)
            {
                _resampler = new WdlResampler();
                _resampler.SetMode(true, 2, false);
                _resampler.SetFilterParms();
                _resampler.SetFeedMode(true); // we push whatever the mic delivered
                _resampler.SetRates(format.SampleRate, MicEffects.Rate);
            }
            LoadPlugins(settings.Plugins);
            _capture.DataAvailable += (_, a) => OnData(a.Buffer, a.BytesRecorded);
            _capture.RecordingStopped += (_, a) => { if (a.Exception != null) Failed?.Invoke(a.Exception); };
            _capture.StartRecording();
        }

        // ---------------- VST3 plugins (UI thread) ----------------

        /// <summary>A saved plugin. Plugin is null when it couldn't be loaded on this PC; Error says why. It stays saved either way.</summary>
        public sealed class PluginEntry
        {
            public PluginSlot Slot { get; internal set; } = null!;
            public Vst3Plugin? Plugin { get; internal set; }
            public string? Error { get; internal set; }
            public string Name => Plugin?.Name ?? Path.GetFileNameWithoutExtension(Slot.Path);
        }

        private readonly List<PluginEntry> _plugins = new();
        public IReadOnlyList<PluginEntry> Plugins => _plugins;

        private void LoadPlugins(IEnumerable<PluginSlot> slots)
        {
            foreach (var slot in slots.ToList())
            {
                var entry = new PluginEntry { Slot = slot };
                try
                {
                    entry.Plugin = Vst3Plugin.Load(slot.Path);
                    entry.Plugin.SetState(slot.ComponentState, slot.ControllerState);
                }
                catch (Exception ex) { entry.Error = ex.Message; }
                _plugins.Add(entry);
            }
            PublishPlugins();
        }

        /// <summary>Hands the audio thread the loaded plugins, in order, and mirrors the list into the settings.</summary>
        private void PublishPlugins()
        {
            var live = _plugins.Where(e => e.Plugin != null).Select(e => e.Plugin!).ToArray();
            lock (_lock) _fx.Plugins = live;
            Settings.Plugins = _plugins.Select(e => e.Slot).ToList();
        }

        /// <summary>Adds a plugin at the end of the chain. Throws with a readable message if it can't be loaded.</summary>
        public void AddPlugin(string path)
        {
            _plugins.Add(new PluginEntry { Slot = new PluginSlot(path, null, null), Plugin = Vst3Plugin.Load(path) });
            PublishPlugins();
        }

        public void RemovePlugin(int index)
        {
            var entry = _plugins[index];
            _plugins.RemoveAt(index);
            PublishPlugins(); // the audio thread stops using it here...
            entry.Plugin?.Dispose(); // ...so it can be shut down
        }

        public void ReplacePlugins(IEnumerable<PluginSlot> slots)
        {
            var old = _plugins.ToList();
            _plugins.Clear();
            PublishPlugins();
            foreach (var entry in old) entry.Plugin?.Dispose();
            LoadPlugins(slots);
        }

        /// <summary>Copies each loaded plugin's current state into the settings, ready to save.</summary>
        public void SyncPluginStates()
        {
            // After Dispose the plugins are gone, and the settings already hold their last states: keep them
            // (overwriting with the now-empty list would make SaveSettings erase the mic's saved plugins).
            if (_pluginsReleased) return;
            foreach (var e in _plugins.Where(e => e.Plugin != null))
                e.Slot = e.Slot with { ComponentState = e.Plugin!.GetComponentState(), ControllerState = e.Plugin.GetControllerState() };
            Settings.Plugins = _plugins.Select(e => e.Slot).ToList();
        }

        public void SaveSettings()
        {
            SyncPluginStates();
            Settings.Save(DeviceId);
        }

        /// <summary>Starts or stops sending to the virtual mic. Pass null to stop.</summary>
        public void SetRouted(MMDevice? virtualMicInput)
        {
            // Close the old stream first: it may hold the cable exclusively, which would make the new one fail to open.
            var old = _cable;
            lock (_lock) _cable = null;
            old?.Dispose();
            if (virtualMicInput != null) _cable = Watch(new Output(virtualMicInput, exclusive: true));
        }

        /// <summary>"Hear yourself" on the default output device - for testing; use headphones to avoid feedback.</summary>
        public void SetMonitoring(bool on)
        {
            var old = _monitor;
            lock (_lock) _monitor = null;
            old?.Dispose();
            if (on) _monitor = Watch(new Output(SourcePipeline.DefaultListeningOutput()));
        }

        /// <summary>An output that dies (device reset, cable driver restarted) fails the whole pipeline, so MainForm retries it.</summary>
        private Output Watch(Output output)
        {
            output.Failed += ex => Failed?.Invoke(ex);
            return output;
        }

        private void OnData(byte[] buffer, int bytes)
        {
            lock (_lock)
            {
                if (_disposed) return;
                int frames = bytes / (4 * _inChannels);
                var input = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, frames * 4 * _inChannels));
                if (_mono.Length < frames) _mono = new float[frames];
                for (int f = 0; f < frames; f++)
                {
                    float sum = 0;
                    for (int c = 0; c < _inChannels; c++) sum += input[f * _inChannels + c];
                    _mono[f] = sum / _inChannels;
                }

                float[] samples = _mono;
                int n = frames;
                if (_resampler != null)
                {
                    _resampler.ResamplePrepare(frames, 1, out float[] inBuffer, out int inOffset);
                    Array.Copy(_mono, 0, inBuffer, inOffset, frames);
                    int max = frames * MicEffects.Rate / 8000 + 16; // generous upper bound for any input rate ≥ 8 kHz
                    if (_resampled.Length < max) _resampled = new float[max];
                    n = _resampler.ResampleOut(_resampled, 0, frames, max, 1);
                    samples = _resampled;
                }

                _fx.Process(samples, n, Settings);

                float peak = 0;
                for (int i = 0; i < n; i++) peak = Math.Max(peak, Math.Abs(samples[i]));
                Level = Math.Max(peak, Level * 0.7f);

                _cable?.Write(samples, n);
                _monitor?.Write(samples, n);
            }
        }

        public void Dispose()
        {
            lock (_lock) _disposed = true;
            try { _capture.StopRecording(); } catch { }
            _capture.Dispose();
            _cable?.Dispose();
            _monitor?.Dispose();
            _cable = _monitor = null;
            SyncPluginStates(); // the mic's cached settings reload these the next time it starts
            _pluginsReleased = true;
            lock (_lock)
            {
                _fx.Plugins = Array.Empty<Vst3Plugin>();
                _fx.Dispose();
            }
            foreach (var e in _plugins) e.Plugin?.Dispose();
            _plugins.Clear();
        }

        /// <summary>
        /// One output stream fed by the mic's capture callbacks. The mic and the output device run on different
        /// clocks (a USB mic measured ~580 ppm fast against VB-CABLE), so a plain buffer slowly fills until it
        /// overflows (rising delay, then a dropped chunk) or drains (clicks). Write() resamples by a few hundred
        /// ppm to hold the buffer near TargetMs, and starts with that much silence so the first packets can't underrun.
        /// </summary>
        internal sealed class Output : IDisposable
        {
            // The USB mic on the dev PC stalls for 50-70 ms about once a minute; 40 ms underran on every stall.
            private const double TargetMs = 70;
            public readonly BufferedWaveProvider Buffer = new(WaveFormat.CreateIeeeFloatWaveFormat(MicEffects.Rate, 1))
            {
                BufferDuration = TimeSpan.FromMilliseconds(200), // hard cap; the drift control keeps it near TargetMs
                DiscardOnBufferOverflow = true,
                ReadFully = true, // an underrun plays silence instead of ending the stream
            };
            /// <summary>Raised on the playback thread if the stream dies (device removed or reset).</summary>
            public event Action<Exception>? Failed;
            public int Underruns { get; private set; }
            private readonly WasapiOut _out;
            private readonly WdlResampler _drift = new();
            private readonly byte[] _cushion = new byte[(int)(MicEffects.Rate * TargetMs / 1000) * 4];
            private float[] _resampled = Array.Empty<float>();
            private byte[] _bytes = Array.Empty<byte>();
            private double _level = TargetMs;

            public Output(MMDevice device, bool exclusive = false)
            {
                _drift.SetMode(true, 2, false);
                _drift.SetFilterParms();
                _drift.SetFeedMode(true);
                _drift.SetRates(MicEffects.Rate, MicEffects.Rate);
                Buffer.AddSamples(_cushion, 0, _cushion.Length);
                _out = Open(device, exclusive);
                _out.PlaybackStopped += (_, e) => { if (e.Exception != null) Failed?.Invoke(e.Exception); };
            }

            /// <summary>Queues 48 kHz mono samples, nudging the rate so the queue stays near TargetMs.</summary>
            public void Write(float[] samples, int n)
            {
                double ms = Buffer.BufferedDuration.TotalMilliseconds;
                if (ms < 5) // drained (e.g. a CPU stall): refill the cushion once instead of clicking on every packet
                {
                    Underruns++;
                    Buffer.AddSamples(_cushion, 0, _cushion.Length);
                    ms += TargetMs;
                }
                _level += (ms - _level) * 0.05; // packet timing makes the raw level jitter by ±10 ms
                // ponytail: proportional control only (settles ~6 ms above target at 580 ppm); add an integral term if delay matters
                double ppm = Math.Clamp((_level - TargetMs) * 100, -2000, 2000);
                _drift.SetRates(MicEffects.Rate, MicEffects.Rate * (1 - ppm * 1e-6));

                _drift.ResamplePrepare(n, 1, out float[] inBuffer, out int inOffset);
                Array.Copy(samples, 0, inBuffer, inOffset, n);
                if (_resampled.Length < n + 64) _resampled = new float[n + 64];
                int got = _drift.ResampleOut(_resampled, 0, n, _resampled.Length, 1);
                if (_bytes.Length < got * 4) _bytes = new byte[got * 4];
                System.Buffer.BlockCopy(_resampled, 0, _bytes, 0, got * 4);
                Buffer.AddSamples(_bytes, 0, got * 4);
            }

            private WasapiOut Open(MMDevice device, bool exclusive)
            {
                // Screen-share audio (Discord Go Live, OBS) records every shared-mode stream on the PC, whatever device it
                // plays to, so a shared stream into the virtual mic made viewers hear the mic twice. Exclusive-mode streams
                // skip the Windows mixer and aren't captured. Exclusive has no resampler, so it's used only at our rate.
                if (exclusive && device.AudioClient.MixFormat.SampleRate == MicEffects.Rate)
                {
                    var excl = new WasapiOut(device, AudioClientShareMode.Exclusive, true, 20);
                    try
                    {
                        excl.Init(new MonoToStereoSampleProvider(Buffer.ToSampleProvider()).ToWaveProvider16());
                        excl.Play();
                        return excl;
                    }
                    // ponytail: falls back to shared (stream hears the mic twice again) if another app holds the cable
                    // or exclusive control is turned off for it; surface this in the mic card if it shows up in practice
                    catch { excl.Dispose(); }
                }
                var shared = new WasapiOut(device, AudioClientShareMode.Shared, true, 20);
                try
                {
                    shared.Init(new MonoToStereoSampleProvider(Buffer.ToSampleProvider()));
                    shared.Play();
                    return shared;
                }
                catch (COMException ex) when ((uint)ex.HResult == 0x8889000A) // AUDCLNT_E_DEVICE_IN_USE
                {
                    shared.Dispose();
                    throw new InvalidOperationException(
                        $"Another program is using \"{DeviceNames.Of(device)}\" in exclusive mode, so MKei can't send audio to it. " +
                        "Close that program (or MKei's other copy) and try again.");
                }
            }

            public void Dispose() => _out.Dispose();
        }
    }

    /// <summary>
    /// Voice filter files (.mkvoice, JSON): a mic's built-in tool values plus its VST3 plugins with their settings,
    /// to keep or move to another PC. Plugins aren't inside the file, only their name, location and settings.
    /// </summary>
    public static class VoiceFilter
    {
        public const string Extension = ".mkvoice";
        public const string DialogFilter = "MKei voice filter (*.mkvoice)|*.mkvoice";

        private sealed class FileData
        {
            public string Kind { get; set; } = ""; // set on save; a file without it isn't a voice filter
            public int Format { get; set; } = 1;
            public Dictionary<string, int> Tools { get; set; } = new();
            public List<PluginData> Plugins { get; set; } = new();
        }

        private sealed class PluginData
        {
            public string Name { get; set; } = "";
            public string Path { get; set; } = "";
            public string? ComponentState { get; set; }
            public string? ControllerState { get; set; }
        }

        public static void Save(string file, MicPipeline mic)
        {
            mic.SyncPluginStates();
            var data = new FileData { Kind = "MKei voice filter" };
            foreach (var t in MicSettings.Tools) data.Tools[t.Name] = mic.Settings.Get(t.Name);
            foreach (var e in mic.Plugins)
                data.Plugins.Add(new PluginData
                {
                    Name = e.Name,
                    Path = e.Slot.Path,
                    ComponentState = e.Slot.ComponentState is byte[] c ? Convert.ToBase64String(c) : null,
                    ControllerState = e.Slot.ControllerState is byte[] s ? Convert.ToBase64String(s) : null,
                });
            File.WriteAllText(file, JsonSerializer.Serialize(data, new JsonSerializerOptions { WriteIndented = true }));
        }

        /// <summary>
        /// Applies a voice filter file to the mic. A file can come from anyone and plugins are code, so a plugin is
        /// loaded only from the standard VST3 folder (found by name), or from another location the user approves
        /// through <paramref name="confirmLocation"/>. Returns a note about plugins that weren't loaded, or null.
        /// </summary>
        public static string? Import(string file, MicPipeline mic, Func<string, bool> confirmLocation)
        {
            if (new FileInfo(file).Length > 20 * 1024 * 1024) throw new InvalidOperationException("That file is too large to be a voice filter.");
            FileData? data;
            try { data = JsonSerializer.Deserialize<FileData>(File.ReadAllText(file)); }
            catch (JsonException) { data = null; }
            if (data?.Kind != "MKei voice filter") throw new InvalidOperationException("This is not an MKei voice filter file.");
            if (data.Format > 1) throw new InvalidOperationException("This voice filter was made by a newer version of MKei. Please update MKei to use it.");

            var notes = new List<string>();
            var slots = new List<PluginSlot>();
            foreach (var p in data.Plugins ?? new())
            {
                if (p == null || string.IsNullOrWhiteSpace(p.Path)) continue;
                string? path = Locate(p.Path);
                if (path == null && LocalPath(p.Path) is string local && (File.Exists(local) || Directory.Exists(local)) && confirmLocation(local))
                    path = local;
                if (path == null)
                {
                    notes.Add($"{p.Name}: not installed on this computer (expected in the VST3 folder).");
                    continue;
                }
                slots.Add(new PluginSlot(path, FromBase64(p.ComponentState), FromBase64(p.ControllerState)));
            }
            foreach (var (name, value) in data.Tools ?? new()) mic.Settings.Set(name, value);
            mic.ReplacePlugins(slots);
            notes.AddRange(mic.Plugins.Where(e => e.Plugin == null).Select(e => $"{e.Name}: {e.Error}"));
            return notes.Count == 0 ? null : "Some plugins could not be loaded:\n\n" + string.Join("\n", notes);
        }

        /// <summary>The plugin with the same file name in the standard VST3 folder (C:\Program Files\Common Files\VST3), or null.</summary>
        private static string? Locate(string savedPath)
        {
            string name = Path.GetFileName(savedPath.TrimEnd('\\', '/'));
            string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonProgramFiles), "VST3");
            if (name.Length == 0 || name.IndexOfAny(new[] { '*', '?' }) >= 0 || !Directory.Exists(folder)) return null;
            try { return Directory.EnumerateFileSystemEntries(folder, name, SearchOption.AllDirectories).FirstOrDefault(); }
            catch { return null; }
        }

        /// <summary>
        /// The full path if it's an absolute path on a local drive, else null. Checked before the path is ever touched:
        /// even File.Exists on a network path (\\server\share, //server/share, \\?\UNC\...) makes Windows connect to that
        /// server and offer the user's sign-in hash, so a shared voice filter must not get that far.
        /// </summary>
        internal static string? LocalPath(string path)
        {
            try
            {
                if (!Path.IsPathFullyQualified(path)) return null; // relative paths and "C:foo" depend on the current folder
                string full = Path.GetFullPath(path);
                if (full.StartsWith(@"\\") || full.StartsWith("//")) return null; // UNC and device paths
                return new DriveInfo(full[..2]).DriveType is DriveType.Fixed or DriveType.Removable ? full : null; // not mapped network drives
            }
            catch { return null; }
        }

        private static byte[]? FromBase64(string? text)
        {
            try { return text == null ? null : Convert.FromBase64String(text); }
            catch (FormatException) { return null; }
        }
    }
}
