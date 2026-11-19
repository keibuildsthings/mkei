using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MKei
{
    /// <summary>A microphone's tool settings, saved per device under HKCU\Software\MKei\Mics\&lt;device id&gt;.</summary>
    public sealed class MicSettings
    {
        public int Volume = 100;      // 0-200 %
        public int Suppression;       // 0-100 % of RNNoise mixed in (0 = off)
        public int Gate;              // 0 = off, 1-100 → threshold -70..-25 dB
        public int Bass, Mid, Treble; // ±12 dB
        public int Compressor;        // 0-100, "level out my voice"
        public int Pitch;             // ±12 semitones
        public int Echo;              // 0-100
        public bool Routed;           // send to the virtual mic (VB-CABLE A)

        private static string Key(string deviceId) => $@"Software\MKei\Mics\{deviceId}";

        public static MicSettings Load(string deviceId)
        {
            var s = new MicSettings();
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(Key(deviceId));
                if (k == null) return s;
                int G(string name, int fallback, int min, int max) => Math.Clamp(Convert.ToInt32(k.GetValue(name, fallback)), min, max);
                s.Volume = G("Volume", 100, 0, 200);
                s.Suppression = G("Suppression", 0, 0, 100);
                s.Gate = G("Gate", 0, 0, 100);
                s.Bass = G("Bass", 0, -12, 12);
                s.Mid = G("Mid", 0, -12, 12);
                s.Treble = G("Treble", 0, -12, 12);
                s.Compressor = G("Compressor", 0, 0, 100);
                s.Pitch = G("Pitch", 0, -12, 12);
                s.Echo = G("Echo", 0, 0, 100);
                s.Routed = G("Routed", 0, 0, 1) == 1;
            }
            catch { }
            return s;
        }

        public void Save(string deviceId)
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(Key(deviceId));
                void P(string name, int value) => k.SetValue(name, value, RegistryValueKind.DWord);
                P("Volume", Volume); P("Suppression", Suppression); P("Gate", Gate);
                P("Bass", Bass); P("Mid", Mid); P("Treble", Treble);
                P("Compressor", Compressor); P("Pitch", Pitch); P("Echo", Echo);
                P("Routed", Routed ? 1 : 0);
            }
            catch { } // losing a saved setting isn't worth an error dialog
        }

        /// <summary>Back to defaults for every tool; routing is left as it is.</summary>
        public void ResetTools()
        {
            Volume = 100;
            Suppression = Gate = Bass = Mid = Treble = Compressor = Pitch = Echo = 0;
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

        public void Process(float[] x, int n, MicSettings s)
        {
            float gain = s.Volume / 100f;
            if (gain != 1f)
                for (int i = 0; i < n; i++) x[i] *= gain;

            if (s.Suppression > 0) Denoise(x, n, s.Suppression / 100f);
            if (s.Gate > 0) Gate(x, n, -70f + s.Gate * 0.45f);

            _eq.Set(s.Bass, s.Mid, s.Treble);
            _eq.Process(x.AsSpan(0, n));

            if (s.Compressor > 0) Compress(x, n, s.Compressor / 100f);
            if (s.Pitch != 0) PitchShift(x, n, s.Pitch);
            if (s.Echo > 0) Echo(x, n, s.Echo / 100f);

            // ponytail: hard clip as the safety limiter; a look-ahead limiter if clipping is ever audible
            for (int i = 0; i < n; i++) x[i] = Math.Clamp(x[i], -1f, 1f);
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
        private byte[] _bytes = Array.Empty<byte>();
        private bool _disposed;

        public MicPipeline(MMDevice mic, MicSettings settings)
        {
            DeviceId = mic.ID;
            Settings = settings;
            _capture = new WasapiCapture(mic, true, 20);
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
            _capture.DataAvailable += (_, a) => OnData(a.Buffer, a.BytesRecorded);
            _capture.RecordingStopped += (_, a) => { if (a.Exception != null) Failed?.Invoke(a.Exception); };
            _capture.StartRecording();
        }

        /// <summary>Starts or stops sending to the virtual mic. Pass null to stop.</summary>
        public void SetRouted(MMDevice? virtualMicInput)
        {
            var old = _cable;
            _cable = virtualMicInput == null ? null : new Output(virtualMicInput, exclusive: true);
            old?.Dispose();
        }

        /// <summary>"Hear yourself" on the default output device - for testing; use headphones to avoid feedback.</summary>
        public void SetMonitoring(bool on)
        {
            var old = _monitor;
            _monitor = on ? new Output(SourcePipeline.DefaultListeningOutput()) : null;
            old?.Dispose();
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

                if (_bytes.Length < n * 4) _bytes = new byte[n * 4];
                Buffer.BlockCopy(samples, 0, _bytes, 0, n * 4);
                _cable?.Buffer.AddSamples(_bytes, 0, n * 4);
                _monitor?.Buffer.AddSamples(_bytes, 0, n * 4);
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
            lock (_lock) _fx.Dispose();
        }

        private sealed class Output : IDisposable
        {
            public readonly BufferedWaveProvider Buffer = new(WaveFormat.CreateIeeeFloatWaveFormat(MicEffects.Rate, 1))
            {
                BufferDuration = TimeSpan.FromMilliseconds(200), // caps latency; drops a few ms on overflow
                DiscardOnBufferOverflow = true
            };
            private readonly WasapiOut _out;

            public Output(MMDevice device, bool exclusive = false)
            {
                // Screen-share audio (Discord Go Live, OBS) records every shared-mode stream on the PC, whatever device it
                // plays to, so a shared stream into the virtual mic made viewers hear the mic twice. Exclusive-mode streams
                // skip the Windows mixer and aren't captured. Exclusive has no resampler, so it's used only at our rate.
                if (exclusive && device.AudioClient.MixFormat.SampleRate == MicEffects.Rate)
                {
                    try
                    {
                        _out = new WasapiOut(device, AudioClientShareMode.Exclusive, true, 20);
                        _out.Init(new MonoToStereoSampleProvider(Buffer.ToSampleProvider()).ToWaveProvider16());
                        _out.Play();
                        return;
                    }
                    // ponytail: falls back to shared (stream hears the mic twice again) if another app holds the cable
                    // or exclusive control is turned off for it; surface this in the mic card if it shows up in practice
                    catch { _out?.Dispose(); }
                }
                _out = new WasapiOut(device, AudioClientShareMode.Shared, true, 20);
                _out.Init(new MonoToStereoSampleProvider(Buffer.ToSampleProvider()));
                _out.Play();
            }

            public void Dispose() => _out.Dispose();
        }
    }
}
