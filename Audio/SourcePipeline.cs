using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.Dsp;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace MKei
{
    public enum ChannelLayout { Original, Mono, Stereo, Surround51, Surround71 }

    /// <summary>
    /// Device names, read once per device. Windows takes ~200 ms to read one audio device's name
    /// (measured on the dev PC) while its ID is instant and stable - reading names on every refresh
    /// is what made the Microphones tab freeze for seconds.
    /// </summary>
    internal static class DeviceNames
    {
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> Cache = new();

        public static string Of(MMDevice device) => Cache.GetOrAdd(device.ID, _ => device.FriendlyName);

        /// <summary>Fills the cache off the UI thread at startup, so even the first visit to a page doesn't stall.</summary>
        public static void WarmUp() => System.Threading.Tasks.Task.Run(() =>
        {
            try
            {
                using var enumerator = new MMDeviceEnumerator();
                foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.All, DeviceState.Active))
                    Of(device);
            }
            catch { } // only an optimisation
        });
    }

    /// <summary>
    /// Processes one app's audio on its own:
    ///   app → (routed to VB-CABLE, so its original audio isn't heard) → process-loopback capture
    ///       → bass/mid/treble EQ → pitch → volume + channel layout → this pipeline's own output
    ///       stream on the system default device.
    /// Each pipeline is independent, and Windows mixes their output streams like any other
    /// app's, so several apps can each have their own layout at once. The system default
    /// device is never changed.
    /// </summary>
    public sealed class SourcePipeline : IWaveProvider, IDisposable
    {
        public uint ProcessId { get; }
        /// <summary>The app's process name, captured while it's alive (Windows remembers routes per app, not per process).</summary>
        public string ProcessName { get; }
        public ChannelLayout Layout { get; private set; }
        public WaveFormat WaveFormat { get; private set; } = WaveFormat.CreateIeeeFloatWaveFormat(ProcessLoopbackCapture.SampleRate, 2);

        /// <summary>Raised on a background thread if capture dies (e.g. the app exited).</summary>
        public event Action<Exception>? Failed;

        // Editor values, kept so the editor can reopen showing them.
        public int VolumePercent { get; private set; } = 100;
        public int BassDb { get; private set; }
        public int MidDb { get; private set; }
        public int TrebleDb { get; private set; }
        public int PitchSemitones { get; private set; }

        private volatile float _gain = 1f;
        private volatile bool _pitchOn;
        private readonly ProcessLoopbackCapture _capture;
        private readonly BufferedWaveProvider _buffer;
        private readonly Equalizer _eq;
        private readonly SmbPitchShiftingSampleProvider _pitch;
        private WasapiOut? _output;
        private float[] _stereo = Array.Empty<float>();

        public SourcePipeline(uint processId, ChannelLayout layout, string cableDeviceId)
        {
            ProcessId = processId;
            using (var process = Process.GetProcessById((int)processId))
                ProcessName = process.ProcessName;
            var captureFormat = new WaveFormat(ProcessLoopbackCapture.SampleRate, 16, 2);
            // ponytail: no clock-drift resampling between CABLE and the output device; the small
            // buffer drops a few ms when it overflows, which keeps latency capped at ~150ms.
            _buffer = new BufferedWaveProvider(captureFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(150),
                DiscardOnBufferOverflow = true
            };
            _eq = new Equalizer(_buffer.ToSampleProvider(), 2);
            _pitch = new SmbPitchShiftingSampleProvider(_eq);

            _capture = new ProcessLoopbackCapture(processId);
            _capture.DataAvailable += (data, count) => _buffer.AddSamples(data, 0, count);
            _capture.Failed += ex => Failed?.Invoke(ex);

            try
            {
                _capture.Start();
                SetLayout(layout);
                // Last step: send the app's own output to CABLE, silent unless something plays CABLE back.
                AudioPolicyConfig.SetAppDevice(processId, cableDeviceId);
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        /// <summary>Switches layout; <paramref name="reopen"/> also restarts the output on the same layout (its device setting changed).</summary>
        public void SetLayout(ChannelLayout layout, bool reopen = false)
        {
            if (layout == ChannelLayout.Original) throw new ArgumentException("Original means no pipeline.");
            if (layout == Layout && _output != null && !reopen) return;

            Layout = layout;
            _output?.Dispose();
            WaveFormat = layout switch
            {
                ChannelLayout.Surround51 => new FloatSurroundFormat(6, 0x3F),  // FL FR FC LFE BL BR
                ChannelLayout.Surround71 => new FloatSurroundFormat(8, 0x63F), // + SL SR
                _ => WaveFormat.CreateIeeeFloatWaveFormat(ProcessLoopbackCapture.SampleRate, 2),
            };

            var device = layout is ChannelLayout.Stereo or ChannelLayout.Mono ? StereoOutput() : DefaultListeningOutput();
            _output = new WasapiOut(device, AudioClientShareMode.Shared, true, 30);
            _output.Init(this);
            _output.Play();
        }

        /// <summary>
        /// The Windows default output - the device the user actually listens on. Throws if it's a virtual
        /// cable: Windows often makes a newly installed cable the default, and playing there would be silent.
        /// </summary>
        internal static MMDevice DefaultListeningOutput()
        {
            var device = new MMDeviceEnumerator().GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            string name = DeviceNames.Of(device);
            if (name.Contains("CABLE", StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"Your Windows default output is \"{name}\", a virtual cable, so you wouldn't hear anything. " +
                    "Set your speakers or headphones as the default in Settings → System → Sound → Output, then try again.");
            return device;
        }

        /// <summary>
        /// Settings → "Stereo and mono apps play on": a device ID, or null for the Windows default. Virtual surround
        /// devices (e.g. Razer's "7.1 Surround Sound") process everything played into them, stereo included, so
        /// stereo/mono apps can go straight to the real headphones instead.
        /// </summary>
        internal static string? StereoOutputId
        {
            get => Reg.Get(Reg.Root, "StereoOutput") as string is { Length: > 0 } id ? id : null;
            set => Reg.Set(Reg.Root, ("StereoOutput", value ?? ""));
        }

        /// <summary>The chosen stereo/mono device if it's plugged in and active, else the Windows default.</summary>
        private static MMDevice StereoOutput()
        {
            if (StereoOutputId is string id)
            {
                try
                {
                    var device = new MMDeviceEnumerator().GetDevice(id);
                    if (device.State == DeviceState.Active) return device;
                }
                catch { } // removed: fall back
            }
            return DefaultListeningOutput();
        }

        public void SetVolume(int percent)
        {
            VolumePercent = percent;
            _gain = (float)Math.Pow(percent / 100.0, 2); // perceptual curve, like the old main slider
        }

        public void SetEq(int bassDb, int midDb, int trebleDb)
        {
            (BassDb, MidDb, TrebleDb) = (bassDb, midDb, trebleDb);
            _eq.Set(bassDb, midDb, trebleDb);
        }

        public void SetPitch(int semitones)
        {
            PitchSemitones = semitones;
            _pitch.PitchFactor = (float)Math.Pow(2, semitones / 12.0);
            _pitchOn = semitones != 0; // skip the FFT entirely at 0 - it's the only expensive stage
        }

        public int Read(byte[] buffer, int offset, int count)
        {
            int channels = WaveFormat.Channels;
            int frames = count / (4 * channels);
            if (_stereo.Length < frames * 2) _stereo = new float[frames * 2];

            ISampleProvider source = _pitchOn ? _pitch : _eq;
            int got = source.Read(_stereo, 0, frames * 2);
            if (got < frames * 2) Array.Clear(_stereo, got, frames * 2 - got);

            var output = MemoryMarshal.Cast<byte, float>(buffer.AsSpan(offset, frames * channels * 4));
            Map(_stereo.AsSpan(0, frames * 2), output, Layout, _gain);
            return frames * channels * 4;
        }

        /// <summary>Stereo in → the layout's channels out, with volume applied.</summary>
        internal static void Map(ReadOnlySpan<float> stereo, Span<float> output, ChannelLayout layout, float gain)
        {
            int frames = stereo.Length / 2;
            for (int f = 0; f < frames; f++)
            {
                float l = stereo[2 * f] * gain, r = stereo[2 * f + 1] * gain;
                switch (layout)
                {
                    case ChannelLayout.Mono:
                        output[2 * f] = output[2 * f + 1] = 0.5f * (l + r);
                        break;
                    case ChannelLayout.Surround51:
                    case ChannelLayout.Surround71:
                        // ponytail: plain upmix (center = mid, rears/sides = attenuated copies, no LFE);
                        // use a matrix decoder if it sounds too flat.
                        int ch = layout == ChannelLayout.Surround51 ? 6 : 8;
                        var o = output.Slice(f * ch, ch);
                        o[0] = l; o[1] = r; o[2] = 0.35f * (l + r); o[3] = 0;
                        o[4] = 0.7f * l; o[5] = 0.7f * r;
                        if (ch == 8) { o[6] = 0.7f * l; o[7] = 0.7f * r; }
                        break;
                    default:
                        output[2 * f] = l; output[2 * f + 1] = r;
                        break;
                }
            }
        }

        public void Dispose()
        {
            try { AudioPolicyConfig.ClearAppDevice(ProcessId); } catch { } // app may already be gone
            _capture.Dispose();
            _output?.Dispose();
            _output = null;
        }


        /// <summary>Runs with <c>MKei.exe --selfcheck</c>: checks the channel mapping and that a flat EQ changes nothing.</summary>
        internal static void SelfCheck()
        {
            float[] stereo = { 1f, 0f };
            var outBuf = new float[8];

            Map(stereo, outBuf.AsSpan(0, 2), ChannelLayout.Mono, 1f);
            Trace.Assert(outBuf[0] == 0.5f && outBuf[1] == 0.5f, "mono averages L/R into both");
            Map(stereo, outBuf.AsSpan(0, 2), ChannelLayout.Stereo, 0.5f);
            Trace.Assert(outBuf[0] == 0.5f && outBuf[1] == 0f, "stereo keeps sides and applies gain");
            Map(stereo, outBuf.AsSpan(0, 6), ChannelLayout.Surround51, 1f);
            Trace.Assert(outBuf[0] == 1f && outBuf[2] == 0.35f && outBuf[3] == 0f && outBuf[4] == 0.7f && outBuf[5] == 0f, "5.1 layout");
            Map(stereo, outBuf, ChannelLayout.Surround71, 1f);
            Trace.Assert(outBuf[6] == 0.7f && outBuf[7] == 0f, "7.1 sides");

            var flat = new Equalizer(new SilenceProviderWithValue(0.25f), 2);
            flat.Set(0, 0, 0);
            var samples = new float[4];
            flat.Read(samples, 0, 4);
            Trace.Assert(samples[3] == 0.25f, "flat EQ is bypassed");
        }

        private sealed class SilenceProviderWithValue(float value) : ISampleProvider
        {
            public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(ProcessLoopbackCapture.SampleRate, 2);
            public int Read(float[] buffer, int offset, int count) { Array.Fill(buffer, value, offset, count); return count; }
        }

        /// <summary>
        /// 32-bit float WAVE_FORMAT_EXTENSIBLE with an explicit speaker mask. NAudio's
        /// WaveFormatExtensible always uses the first-N-speakers mask, which is wrong for 7.1.
        /// The field layout mirrors WAVEFORMATEXTENSIBLE; NAudio marshals the object as-is.
        /// </summary>
        [StructLayout(LayoutKind.Sequential, Pack = 2)]
        private sealed class FloatSurroundFormat : WaveFormat
        {
            private readonly short _validBitsPerSample = 32;
            private readonly int _channelMask;
            private readonly Guid _subFormat = new("00000003-0000-0010-8000-00aa00389b71"); // KSDATAFORMAT_SUBTYPE_IEEE_FLOAT

            public FloatSurroundFormat(int channels, int channelMask)
                : base(ProcessLoopbackCapture.SampleRate, 32, channels)
            {
                waveFormatTag = WaveFormatEncoding.Extensible;
                extraSize = 22;
                _channelMask = channelMask;
            }
        }
    }

    /// <summary>
    /// Bass (low shelf 200 Hz), mid (peak 1 kHz), treble (high shelf 4 kHz) for interleaved audio
    /// with any channel count; bypassed when flat. Pull it as an ISampleProvider, or call Process directly.
    /// </summary>
    internal sealed class Equalizer(ISampleProvider? source, int channels) : ISampleProvider
    {
        private BiQuadFilter[]? _filters; // [band * channels + channel]; swapped whole, so the audio thread never sees a half-built set
        private (int, int, int) _gains;

        public WaveFormat WaveFormat => source?.WaveFormat ?? WaveFormat.CreateIeeeFloatWaveFormat(48000, channels);

        public void Set(int bassDb, int midDb, int trebleDb)
        {
            if (_gains == (bassDb, midDb, trebleDb) && (_filters != null || _gains == (0, 0, 0))) return;
            _gains = (bassDb, midDb, trebleDb);
            if (bassDb == 0 && midDb == 0 && trebleDb == 0) { _filters = null; return; }
            float rate = WaveFormat.SampleRate;
            var f = new BiQuadFilter[3 * channels];
            for (int ch = 0; ch < channels; ch++)
            {
                f[ch] = BiQuadFilter.LowShelf(rate, 200, 1, bassDb);
                f[channels + ch] = BiQuadFilter.PeakingEQ(rate, 1000, 0.7f, midDb);
                f[2 * channels + ch] = BiQuadFilter.HighShelf(rate, 4000, 1, trebleDb);
            }
            _filters = f;
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int read = source!.Read(buffer, offset, count);
            Process(buffer.AsSpan(offset, read));
            return read;
        }

        public void Process(Span<float> samples)
        {
            var f = _filters;
            if (f == null) return;
            for (int i = 0; i < samples.Length; i++)
            {
                int ch = i % channels;
                samples[i] = f[2 * channels + ch].Transform(f[channels + ch].Transform(f[ch].Transform(samples[i])));
            }
        }
    }
}
