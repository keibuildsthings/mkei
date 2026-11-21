using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace MKei
{
    /// <summary>
    /// A VST3 audio effect running on the microphone (48 kHz, mono in and out; stereo-only plugins get the mono
    /// signal on both channels and their output is averaged back to mono).
    ///
    /// Plugin methods are called through raw vtable function pointers, and the objects MKei hands to the plugin
    /// (host application, edit handler, streams, messages, parameter changes) are hand-built native vtables
    /// (<see cref="NativeObject"/>). .NET's COM wrappers aren't used: they're apartment-bound, and the plugin is
    /// created on the UI thread but processes on the capture thread. Interface IDs, method order and struct layouts
    /// were checked against Steinberg's vst3_pluginterfaces headers.
    ///
    /// Must be created, edited and disposed on the UI thread; <see cref="Process"/> runs on the audio thread.
    /// ponytail: no crash isolation — a plugin that crashes takes MKei down with it (an out-of-process host would fix that).
    /// </summary>
    public sealed unsafe class Vst3Plugin : IDisposable
    {
        public const int SampleRate = 48000;
        private const int MaxBlock = 4096, MaxChannels = 8;

        /// <summary>What the user picked: a .vst3 file or a .vst3 bundle folder.</summary>
        public string Path { get; }
        public string Name { get; }
        public bool HasEditor => _controller != IntPtr.Zero;

        private IntPtr _factory, _component, _processor, _controller, _componentCp, _controllerCp;
        private bool _sharedController; // the component object is its own edit controller
        private bool _active;
        private readonly ComponentHandler _handler;
        private readonly ParameterChanges _paramChanges = new();
        private readonly ConcurrentQueue<(uint Id, double Value)> _edits = new();
        private int _inChannels, _outChannels;
        private IntPtr _memory; // one block for ProcessData, bus structs, channel pointers and sample buffers
        private ProcessData* _data;
        private float* _in, _out;
        private Form? _editorWindow;

        private Vst3Plugin(string path, string name)
        {
            Path = path;
            Name = name;
            _handler = new ComponentHandler(this);
        }

        /// <summary>Loads the first audio effect in a .vst3 file or bundle and readies it for 48 kHz mono. Throws with a readable message.</summary>
        public static Vst3Plugin Load(string path)
        {
            string binary = ResolveBinary(path);
            IntPtr module;
            try { module = NativeLibrary.Load(binary); }
            catch (Exception ex) { throw new InvalidOperationException($"The plugin file could not be loaded ({ex.Message}). MKei needs 64-bit VST3 plugins."); }
            if (NativeLibrary.TryGetExport(module, "InitDll", out IntPtr initDll)) ((delegate* unmanaged<byte>)initDll)();
            if (!NativeLibrary.TryGetExport(module, "GetPluginFactory", out IntPtr getFactory))
                throw new InvalidOperationException("This file is not a VST3 plugin.");
            IntPtr factory = ((delegate* unmanaged<IntPtr>)getFactory)();
            if (factory == IntPtr.Zero) throw new InvalidOperationException("The plugin did not provide a plugin factory.");

            // First class whose category is "Audio Module Class" (an audio processor component).
            int count = ((delegate* unmanaged<IntPtr, int>)Vt(factory, 4))(factory);
            PClassInfo info = default;
            bool found = false;
            for (int i = 0; i < count && !found; i++)
            {
                if (((delegate* unmanaged<IntPtr, int, PClassInfo*, int>)Vt(factory, 5))(factory, i, &info) != 0) continue;
                found = Ascii(info.Category, 32) == "Audio Module Class";
            }
            if (!found)
            {
                Release(factory);
                throw new InvalidOperationException("No audio effect was found in this plugin.");
            }

            var plugin = new Vst3Plugin(path, Ascii(info.Name, 64)) { _factory = factory };
            try
            {
                plugin.Create(info.Cid);
                return plugin;
            }
            catch
            {
                plugin.Dispose();
                throw;
            }
        }

        /// <summary>A .vst3 bundle is a folder; the 64-bit binary lives at Contents\x86_64-win\&lt;name&gt;.vst3.</summary>
        private static string ResolveBinary(string path)
        {
            if (File.Exists(path)) return path;
            if (Directory.Exists(path))
            {
                string inner = System.IO.Path.Combine(path, "Contents", "x86_64-win", System.IO.Path.GetFileName(path));
                if (File.Exists(inner)) return inner;
                throw new InvalidOperationException("This VST3 bundle has no 64-bit Windows version (Contents\\x86_64-win).");
            }
            throw new FileNotFoundException($"The plugin was not found: {path}");
        }

        private void Create(Guid classId)
        {
            Guid iid = Iid.IComponent;
            IntPtr component;
            Check(((delegate* unmanaged<IntPtr, Guid*, Guid*, IntPtr*, int>)Vt(_factory, 6))(_factory, &classId, &iid, &component), "create the effect");
            _component = component;
            Check(((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(_component, 3))(_component, HostApplication.Instance.Ptr), "initialize the effect");
            _processor = QueryInterface(_component, Iid.IAudioProcessor)
                ?? throw new InvalidOperationException("The plugin is not an audio effect (no audio processor).");

            // Edit controller: either the component itself, or a separate class that is created and connected.
            if (QueryInterface(_component, Iid.IEditController) is IntPtr same)
            {
                _controller = same;
                _sharedController = true;
            }
            else
            {
                Guid controllerId;
                if (((delegate* unmanaged<IntPtr, Guid*, int>)Vt(_component, 5))(_component, &controllerId) == 0)
                {
                    Guid ec = Iid.IEditController;
                    IntPtr controller;
                    if (((delegate* unmanaged<IntPtr, Guid*, Guid*, IntPtr*, int>)Vt(_factory, 6))(_factory, &controllerId, &ec, &controller) == 0
                        && ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(controller, 3))(controller, HostApplication.Instance.Ptr) == 0)
                        _controller = controller;
                }
                if (_controller != IntPtr.Zero
                    && QueryInterface(_component, Iid.IConnectionPoint) is IntPtr cp1
                    && QueryInterface(_controller, Iid.IConnectionPoint) is IntPtr cp2)
                {
                    _componentCp = cp1;
                    _controllerCp = cp2;
                    ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(cp1, 3))(cp1, cp2);
                    ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(cp2, 3))(cp2, cp1);
                }
            }
            if (_controller != IntPtr.Zero)
            {
                ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(_controller, 16))(_controller, _handler.Ptr);
                if (GetComponentState() is byte[] state) SetControllerComponentState(state);
            }

            SetUpBuses();
            var setup = new ProcessSetup { ProcessMode = 0, SymbolicSampleSize = 0, MaxSamplesPerBlock = MaxBlock, SampleRate = SampleRate };
            Check(((delegate* unmanaged<IntPtr, ProcessSetup*, int>)Vt(_processor, 7))(_processor, &setup), "set up 48 kHz processing");
            Check(((delegate* unmanaged<IntPtr, byte, int>)Vt(_component, 11))(_component, 1), "activate the effect");
            ((delegate* unmanaged<IntPtr, byte, int>)Vt(_processor, 8))(_processor, 1); // setProcessing (some plugins return "not implemented")
            _active = true;
        }

        /// <summary>Asks for mono in/out, else stereo; activates only the main buses and allocates every buffer once.</summary>
        private void SetUpBuses()
        {
            int ins = ((delegate* unmanaged<IntPtr, int, int, int>)Vt(_component, 7))(_component, 0, 0);  // kAudio, kInput
            int outs = ((delegate* unmanaged<IntPtr, int, int, int>)Vt(_component, 7))(_component, 0, 1); // kAudio, kOutput
            if (ins < 1 || outs < 1) throw new InvalidOperationException("The plugin has no audio input or output, so it can't process a microphone.");

            ulong[] inArr = new ulong[ins], outArr = new ulong[outs];
            ulong Arrangement(int dir, int index)
            {
                ulong a = 0;
                ((delegate* unmanaged<IntPtr, int, int, ulong*, int>)Vt(_processor, 4))(_processor, dir, index, &a);
                return a;
            }
            for (int i = 0; i < ins; i++) inArr[i] = Arrangement(0, i);
            for (int i = 0; i < outs; i++) outArr[i] = Arrangement(1, i);
            foreach (ulong wanted in new[] { SpeakerMono, SpeakerStereo })
            {
                inArr[0] = outArr[0] = wanted;
                fixed (ulong* pi = inArr, po = outArr)
                    if (((delegate* unmanaged<IntPtr, ulong*, int, ulong*, int, int>)Vt(_processor, 3))(_processor, pi, ins, po, outs) == 0) break;
            }
            for (int i = 0; i < ins; i++) inArr[i] = Arrangement(0, i);
            for (int i = 0; i < outs; i++) outArr[i] = Arrangement(1, i);
            _inChannels = Math.Clamp(BitOperations.PopCount(inArr[0]), 1, MaxChannels);
            _outChannels = Math.Clamp(BitOperations.PopCount(outArr[0]), 1, MaxChannels);
            for (int i = 0; i < ins; i++) ((delegate* unmanaged<IntPtr, int, int, int, byte, int>)Vt(_component, 10))(_component, 0, 0, i, i == 0 ? (byte)1 : (byte)0);
            for (int i = 0; i < outs; i++) ((delegate* unmanaged<IntPtr, int, int, int, byte, int>)Vt(_component, 10))(_component, 0, 1, i, i == 0 ? (byte)1 : (byte)0);

            // Layout: ProcessData | input buses | output buses | channel pointers | samples (in, out, scratch for aux buses).
            int busBytes = sizeof(AudioBusBuffers);
            int pointerCount = (ins + outs) * MaxChannels;
            int floats = (_inChannels + _outChannels + 1) * MaxBlock;
            int size = sizeof(ProcessData) + (ins + outs) * busBytes + pointerCount * IntPtr.Size + floats * sizeof(float);
            _memory = Marshal.AllocHGlobal(size);
            new Span<byte>((void*)_memory, size).Clear();
            byte* p = (byte*)_memory;
            _data = (ProcessData*)p; p += sizeof(ProcessData);
            var inBuses = (AudioBusBuffers*)p; p += ins * busBytes;
            var outBuses = (AudioBusBuffers*)p; p += outs * busBytes;
            var pointers = (float**)p; p += pointerCount * IntPtr.Size;
            _in = (float*)p;
            _out = _in + _inChannels * MaxBlock;
            float* scratch = _out + _outChannels * MaxBlock;

            void Bus(AudioBusBuffers* bus, ulong arrangement, float* samples, bool main, ref float** next)
            {
                int channels = main ? (samples == _in ? _inChannels : _outChannels) : Math.Min(BitOperations.PopCount(arrangement), MaxChannels);
                bus->NumChannels = channels;
                bus->ChannelBuffers = next;
                for (int c = 0; c < channels; c++) next[c] = main ? samples + c * MaxBlock : scratch;
                next += MaxChannels;
            }
            float** cursor = pointers;
            for (int i = 0; i < ins; i++) Bus(inBuses + i, inArr[i], _in, i == 0, ref cursor);
            for (int i = 0; i < outs; i++) Bus(outBuses + i, outArr[i], _out, i == 0, ref cursor);
            _data->NumInputs = ins;
            _data->NumOutputs = outs;
            _data->Inputs = inBuses;
            _data->Outputs = outBuses;
            _data->InputParameterChanges = _paramChanges.Ptr;
        }

        /// <summary>Runs the effect over 48 kHz mono samples in place. Audio thread.</summary>
        public void Process(float[] x, int n)
        {
            if (!_active) return;
            for (int start = 0; start < n; start += MaxBlock)
            {
                int len = Math.Min(MaxBlock, n - start);
                for (int c = 0; c < _inChannels; c++)
                    new ReadOnlySpan<float>(x, start, len).CopyTo(new Span<float>(_in + c * MaxBlock, len));
                _paramChanges.Load(_edits);
                _data->NumSamples = len;
                if (((delegate* unmanaged<IntPtr, ProcessData*, int>)Vt(_processor, 9))(_processor, _data) != 0) continue; // failed block: leave it dry
                for (int i = 0; i < len; i++)
                {
                    float sum = 0;
                    for (int c = 0; c < _outChannels; c++) sum += _out[c * MaxBlock + i];
                    x[start + i] = sum / _outChannels;
                }
            }
        }

        // ---------------- State (saved per mic and in voice filter files) ----------------

        public byte[]? GetComponentState() => ReadState(_component, 13);
        public byte[]? GetControllerState() => _controller == IntPtr.Zero || _sharedController ? null : ReadState(_controller, 7);

        public void SetState(byte[]? component, byte[]? controller)
        {
            if (component != null)
            {
                WriteState(_component, 12, component);
                SetControllerComponentState(component);
            }
            if (controller != null && _controller != IntPtr.Zero && !_sharedController) WriteState(_controller, 6, controller);
        }

        private void SetControllerComponentState(byte[] state)
        {
            if (_controller != IntPtr.Zero) WriteState(_controller, 5, state);
        }

        private static byte[]? ReadState(IntPtr obj, int slot)
        {
            var stream = new BStream();
            try { return ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(obj, slot))(obj, stream.Ptr) == 0 ? stream.Data.ToArray() : null; }
            finally { stream.ReleaseOwn(); }
        }

        private static void WriteState(IntPtr obj, int slot, byte[] state)
        {
            var stream = new BStream(state);
            try { ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(obj, slot))(obj, stream.Ptr); }
            finally { stream.ReleaseOwn(); }
        }

        // ---------------- Editor window ----------------

        /// <summary>Opens (or brings forward) the plugin's own settings window.</summary>
        public void ShowEditor(IWin32Window owner)
        {
            if (_editorWindow is { IsDisposed: false })
            {
                _editorWindow.Activate();
                return;
            }
            if (_controller == IntPtr.Zero) throw new InvalidOperationException("This plugin has no settings window.");
            IntPtr view;
            fixed (byte* editor = "editor\0"u8) view = ((delegate* unmanaged<IntPtr, byte*, IntPtr>)Vt(_controller, 17))(_controller, editor);
            if (view == IntPtr.Zero) throw new InvalidOperationException("This plugin has no settings window.");
            bool hwnd;
            fixed (byte* type = "HWND\0"u8) hwnd = ((delegate* unmanaged<IntPtr, byte*, int>)Vt(view, 3))(view, type) == 0;
            if (!hwnd)
            {
                Release(view);
                throw new InvalidOperationException("This plugin's settings window isn't supported on Windows.");
            }

            var form = new Form
            {
                Text = Name,
                FormBorderStyle = FormBorderStyle.FixedSingle,
                MaximizeBox = false,
                MinimizeBox = false,
                ShowInTaskbar = false,
                StartPosition = FormStartPosition.CenterParent,
                Icon = (owner as Form)?.Icon,
            };
            var frame = new PlugFrame(form);
            ViewRect rect;
            ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(view, 12))(view, frame.Ptr); // setFrame
            if (((delegate* unmanaged<IntPtr, ViewRect*, int>)Vt(view, 9))(view, &rect) == 0 && rect.Right > rect.Left)
                form.ClientSize = new Size(rect.Right - rect.Left, rect.Bottom - rect.Top);
            form.HandleCreated += (_, _) =>
            {
                fixed (byte* type = "HWND\0"u8) ((delegate* unmanaged<IntPtr, IntPtr, byte*, int>)Vt(view, 4))(view, form.Handle, type); // attached
            };
            form.FormClosed += (_, _) =>
            {
                ((delegate* unmanaged<IntPtr, int>)Vt(view, 5))(view); // removed
                ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(view, 12))(view, IntPtr.Zero);
                Release(view);
                frame.ReleaseOwn();
                _editorWindow = null;
            };
            frame.View = view;
            _editorWindow = form;
            form.Show(owner);
        }

        public void Dispose()
        {
            _editorWindow?.Close();
            if (_active)
            {
                ((delegate* unmanaged<IntPtr, byte, int>)Vt(_processor, 8))(_processor, 0);
                ((delegate* unmanaged<IntPtr, byte, int>)Vt(_component, 11))(_component, 0);
                _active = false;
            }
            if (_componentCp != IntPtr.Zero)
            {
                ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(_componentCp, 4))(_componentCp, _controllerCp);
                ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(_controllerCp, 4))(_controllerCp, _componentCp);
                Release(_componentCp);
                Release(_controllerCp);
                _componentCp = _controllerCp = IntPtr.Zero;
            }
            if (_controller != IntPtr.Zero)
            {
                ((delegate* unmanaged<IntPtr, IntPtr, int>)Vt(_controller, 16))(_controller, IntPtr.Zero);
                if (!_sharedController) ((delegate* unmanaged<IntPtr, int>)Vt(_controller, 4))(_controller); // terminate
                Release(_controller);
                _controller = IntPtr.Zero;
            }
            if (_processor != IntPtr.Zero) { Release(_processor); _processor = IntPtr.Zero; }
            if (_component != IntPtr.Zero)
            {
                ((delegate* unmanaged<IntPtr, int>)Vt(_component, 4))(_component);
                Release(_component);
                _component = IntPtr.Zero;
            }
            if (_factory != IntPtr.Zero) { Release(_factory); _factory = IntPtr.Zero; }
            if (_memory != IntPtr.Zero) { Marshal.FreeHGlobal(_memory); _memory = IntPtr.Zero; }
            // ponytail: the plugin DLL stays loaded until MKei exits (unloading crashes some plugins); fine for a handful of plugins.
        }

        // ---------------- Plumbing ----------------

        private const ulong SpeakerMono = 1UL << 19, SpeakerStereo = 3;

        private static IntPtr Vt(IntPtr obj, int slot) => (*(IntPtr**)obj)[slot];
        private static void Release(IntPtr obj) => ((delegate* unmanaged<IntPtr, uint>)Vt(obj, 2))(obj);

        private static IntPtr? QueryInterface(IntPtr obj, Guid iid)
        {
            IntPtr result;
            return ((delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)Vt(obj, 0))(obj, &iid, &result) == 0 && result != IntPtr.Zero ? result : null;
        }

        private static void Check(int result, string what)
        {
            if (result != 0) throw new InvalidOperationException($"The plugin failed to {what} (code 0x{result:X8}).");
        }

        private static string Ascii(byte* text, int max)
        {
            int n = 0;
            while (n < max && text[n] != 0) n++;
            return Encoding.UTF8.GetString(text, n);
        }

        internal void QueueEdit(uint id, double value) => _edits.Enqueue((id, value));

        [StructLayout(LayoutKind.Sequential)]
        private struct PClassInfo
        {
            public Guid Cid;
            public int Cardinality;
            public fixed byte Category[32];
            public fixed byte Name[64];
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessSetup { public int ProcessMode, SymbolicSampleSize, MaxSamplesPerBlock; public double SampleRate; }

        [StructLayout(LayoutKind.Sequential)]
        private struct AudioBusBuffers { public int NumChannels; public ulong SilenceFlags; public float** ChannelBuffers; }

        [StructLayout(LayoutKind.Sequential)]
        private struct ProcessData
        {
            public int ProcessMode, SymbolicSampleSize, NumSamples, NumInputs, NumOutputs;
            public AudioBusBuffers* Inputs, Outputs;
            public IntPtr InputParameterChanges, OutputParameterChanges, InputEvents, OutputEvents, ProcessContext;
        }

        /// <summary>Runs with <c>MKei.exe --selfcheck</c>: struct layouts and interface IDs match the VST3 SDK (x64).</summary>
        internal static void SelfCheck()
        {
            System.Diagnostics.Trace.Assert(sizeof(PClassInfo) == 116 && sizeof(ProcessSetup) == 24 && sizeof(AudioBusBuffers) == 24
                && sizeof(ProcessData) == 80 && sizeof(ViewRect) == 16, "VST3 struct layouts");
            byte[] fu = Iid.FUnknown.ToByteArray();
            System.Diagnostics.Trace.Assert(fu[8] == 0xC0 && fu[15] == 0x46 && Iid.IComponent.ToString() == "e831ff31-f2d5-4301-928e-bbee25697802", "VST3 interface IDs");
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct ViewRect { public int Left, Top, Right, Bottom; }

    /// <summary>VST3 interface IDs, from DECLARE_CLASS_IID in the SDK headers (COM-compatible byte order on Windows).</summary>
    internal static class Iid
    {
        private static Guid Uid(uint l1, uint l2, uint l3, uint l4) => new((int)l1, (short)(l2 >> 16), (short)l2,
            (byte)(l3 >> 24), (byte)(l3 >> 16), (byte)(l3 >> 8), (byte)l3, (byte)(l4 >> 24), (byte)(l4 >> 16), (byte)(l4 >> 8), (byte)l4);

        public static readonly Guid FUnknown = Uid(0x00000000, 0x00000000, 0xC0000000, 0x00000046);
        public static readonly Guid IComponent = Uid(0xE831FF31, 0xF2D54301, 0x928EBBEE, 0x25697802);
        public static readonly Guid IAudioProcessor = Uid(0x42043F99, 0xB7DA453C, 0xA569E79D, 0x9AAEC33D);
        public static readonly Guid IEditController = Uid(0xDCD7BBE3, 0x7742448D, 0xA874AACC, 0x979C759E);
        public static readonly Guid IConnectionPoint = Uid(0x70A4156F, 0x6E6E4026, 0x989148BF, 0xAA60D8D1);
        public static readonly Guid IComponentHandler = Uid(0x93A0BEA3, 0x0BD045DB, 0x8E890B0C, 0xC1E46AC6);
        public static readonly Guid IHostApplication = Uid(0x58E595CC, 0xDB2D4969, 0x8B6AAF8C, 0x36A664E5);
        public static readonly Guid IPlugFrame = Uid(0x367FAF01, 0xAFA94693, 0x8D4DA2A0, 0xED0882A3);
        public static readonly Guid IBStream = Uid(0xC3BF6EA2, 0x30994752, 0x9B6BF990, 0x1EE33E9B);
        public static readonly Guid IMessage = Uid(0x936F033B, 0xC6C047DB, 0xBB0882F8, 0x13C1E613);
        public static readonly Guid IAttributeList = Uid(0x1E5F0AEB, 0xCC7F4533, 0xA2544011, 0x38AD5EE4);
        public static readonly Guid IParameterChanges = Uid(0xA4779663, 0x0BB64A56, 0xB44384A8, 0x466FEB9D);
        public static readonly Guid IParamValueQueue = Uid(0x01263A18, 0xED074F6F, 0x98C9D356, 0x4686F9BA);
    }

    /// <summary>
    /// An object a plugin can call: a native block [vtable pointer, GCHandle to this]. Reference counted like COM;
    /// the creator holds the first reference, and the block is freed when the count reaches zero.
    /// </summary>
    internal abstract unsafe class NativeObject
    {
        public IntPtr Ptr { get; }
        private int _refs = 1;
        private GCHandle _self;
        private readonly Guid _iid;

        protected NativeObject(IntPtr vtable, Guid iid)
        {
            _iid = iid;
            _self = GCHandle.Alloc(this);
            Ptr = Marshal.AllocHGlobal(2 * IntPtr.Size);
            ((IntPtr*)Ptr)[0] = vtable;
            ((IntPtr*)Ptr)[1] = GCHandle.ToIntPtr(_self);
        }

        protected static T Of<T>(IntPtr self) where T : NativeObject => (T)GCHandle.FromIntPtr(((IntPtr*)self)[1]).Target!;

        /// <summary>Drops the creator's reference.</summary>
        public void ReleaseOwn() => ReleaseCore(Ptr);

        protected virtual void Free() { }

        protected static IntPtr Table(params IntPtr[] methods)
        {
            var table = (IntPtr*)Marshal.AllocHGlobal(methods.Length * IntPtr.Size); // lives for the process
            for (int i = 0; i < methods.Length; i++) table[i] = methods[i];
            return (IntPtr)table;
        }

        protected static IntPtr Unknown0 => (IntPtr)(delegate* unmanaged<IntPtr, Guid*, IntPtr*, int>)&QueryInterface;
        protected static IntPtr Unknown1 => (IntPtr)(delegate* unmanaged<IntPtr, uint>)&AddRef;
        protected static IntPtr Unknown2 => (IntPtr)(delegate* unmanaged<IntPtr, uint>)&Release;

        [UnmanagedCallersOnly]
        private static int QueryInterface(IntPtr self, Guid* iid, IntPtr* obj)
        {
            var o = Of<NativeObject>(self);
            if (*iid == Iid.FUnknown || *iid == o._iid)
            {
                Interlocked.Increment(ref o._refs);
                *obj = self;
                return 0;
            }
            *obj = IntPtr.Zero;
            return unchecked((int)0x80004002); // kNoInterface
        }

        [UnmanagedCallersOnly]
        private static uint AddRef(IntPtr self) => (uint)Interlocked.Increment(ref Of<NativeObject>(self)._refs);

        [UnmanagedCallersOnly]
        private static uint Release(IntPtr self) => ReleaseCore(self);

        private static uint ReleaseCore(IntPtr self)
        {
            var o = Of<NativeObject>(self);
            int refs = Interlocked.Decrement(ref o._refs);
            if (refs == 0)
            {
                o.Free();
                o._self.Free();
                Marshal.FreeHGlobal(o.Ptr);
            }
            return (uint)Math.Max(refs, 0);
        }

        protected static byte[] Utf8(byte* text)
        {
            int n = 0;
            while (text[n] != 0) n++;
            return new ReadOnlySpan<byte>(text, n).ToArray();
        }
    }

    /// <summary>IHostApplication: MKei's name, and the messages / attribute lists plugins ask the host to create.</summary>
    internal sealed unsafe class HostApplication : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, char*, int>)&GetName,
            (IntPtr)(delegate* unmanaged<IntPtr, Guid*, Guid*, IntPtr*, int>)&CreateInstance);
        public static readonly HostApplication Instance = new(); // after VTable: static fields initialize in order

        private HostApplication() : base(VTable, Iid.IHostApplication) { }

        [UnmanagedCallersOnly]
        private static int GetName(IntPtr self, char* name)
        {
            "MKei\0".AsSpan().CopyTo(new Span<char>(name, 128));
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int CreateInstance(IntPtr self, Guid* cid, Guid* iid, IntPtr* obj)
        {
            if (*cid == Iid.IMessage && *iid == Iid.IMessage) { *obj = new Message().Ptr; return 0; }
            if (*cid == Iid.IAttributeList && *iid == Iid.IAttributeList) { *obj = new AttributeList().Ptr; return 0; }
            *obj = IntPtr.Zero;
            return 1; // kResultFalse
        }
    }

    /// <summary>IComponentHandler: parameter changes made in the plugin's window are queued for the audio thread.</summary>
    internal sealed unsafe class ComponentHandler : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, uint, int>)&Ok,
            (IntPtr)(delegate* unmanaged<IntPtr, uint, double, int>)&PerformEdit,
            (IntPtr)(delegate* unmanaged<IntPtr, uint, int>)&Ok,
            (IntPtr)(delegate* unmanaged<IntPtr, int, int>)&RestartComponent);
        private readonly Vst3Plugin _plugin;

        public ComponentHandler(Vst3Plugin plugin) : base(VTable, Iid.IComponentHandler) => _plugin = plugin;

        [UnmanagedCallersOnly] private static int Ok(IntPtr self, uint id) => 0;

        [UnmanagedCallersOnly]
        private static int PerformEdit(IntPtr self, uint id, double value)
        {
            Of<ComponentHandler>(self)._plugin.QueueEdit(id, value);
            return 0;
        }

        // ponytail: ignores restart requests (latency / bus changes); reload the plugin if one ever needs them
        [UnmanagedCallersOnly] private static int RestartComponent(IntPtr self, int flags) => 0;
    }

    /// <summary>IPlugFrame: lets the plugin's settings view resize its window.</summary>
    internal sealed unsafe class PlugFrame : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr, ViewRect*, int>)&ResizeView);
        private readonly Form _form;
        public IntPtr View;

        public PlugFrame(Form form) : base(VTable, Iid.IPlugFrame) => _form = form;

        [UnmanagedCallersOnly]
        private static int ResizeView(IntPtr self, IntPtr view, ViewRect* rect)
        {
            var frame = Of<PlugFrame>(self);
            frame._form.ClientSize = new Size(rect->Right - rect->Left, rect->Bottom - rect->Top);
            ((delegate* unmanaged<IntPtr, ViewRect*, int>)(*(IntPtr**)view)[10])(view, rect); // onSize
            return 0;
        }
    }

    /// <summary>IBStream over a memory buffer, for plugin state.</summary>
    internal sealed unsafe class BStream : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, int, int*, int>)&Read,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, int, int*, int>)&Write,
            (IntPtr)(delegate* unmanaged<IntPtr, long, int, long*, int>)&Seek,
            (IntPtr)(delegate* unmanaged<IntPtr, long*, int>)&Tell);
        public readonly MemoryStream Data;

        public BStream(byte[]? contents = null) : base(VTable, Iid.IBStream) =>
            Data = contents == null ? new MemoryStream() : new MemoryStream(contents, writable: false);

        [UnmanagedCallersOnly]
        private static int Read(IntPtr self, byte* buffer, int count, int* read)
        {
            int n = Of<BStream>(self).Data.Read(new Span<byte>(buffer, Math.Max(count, 0)));
            if (read != null) *read = n;
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int Write(IntPtr self, byte* buffer, int count, int* written)
        {
            var data = Of<BStream>(self).Data;
            if (!data.CanWrite) return 1;
            data.Write(new ReadOnlySpan<byte>(buffer, Math.Max(count, 0)));
            if (written != null) *written = count;
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int Seek(IntPtr self, long pos, int mode, long* result)
        {
            var data = Of<BStream>(self).Data;
            long target = mode switch { 1 => data.Position + pos, 2 => data.Length + pos, _ => pos };
            if (target < 0) return 1;
            data.Position = target;
            if (result != null) *result = target;
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int Tell(IntPtr self, long* pos)
        {
            *pos = Of<BStream>(self).Data.Position;
            return 0;
        }
    }

    /// <summary>IMessage: how a plugin's processor and settings window talk to each other (JUCE plugins rely on it).</summary>
    internal sealed unsafe class Message : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr>)&GetMessageId,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, void>)&SetMessageId,
            (IntPtr)(delegate* unmanaged<IntPtr, IntPtr>)&GetAttributes);
        private IntPtr _id;
        private readonly AttributeList _attributes = new();

        public Message() : base(VTable, Iid.IMessage) { }

        protected override void Free()
        {
            if (_id != IntPtr.Zero) Marshal.FreeHGlobal(_id);
            _attributes.ReleaseOwn();
        }

        [UnmanagedCallersOnly] private static IntPtr GetMessageId(IntPtr self) => Of<Message>(self)._id;

        [UnmanagedCallersOnly]
        private static void SetMessageId(IntPtr self, byte* id)
        {
            var m = Of<Message>(self);
            if (m._id != IntPtr.Zero) Marshal.FreeHGlobal(m._id);
            m._id = IntPtr.Zero;
            if (id == null) return;
            byte[] text = Utf8(id);
            m._id = Marshal.AllocHGlobal(text.Length + 1);
            Marshal.Copy(text, 0, m._id, text.Length);
            ((byte*)m._id)[text.Length] = 0;
        }

        [UnmanagedCallersOnly] private static IntPtr GetAttributes(IntPtr self) => Of<Message>(self)._attributes.Ptr;
    }

    /// <summary>IAttributeList: named ints, floats, strings and binary blobs carried by a message.</summary>
    internal sealed unsafe class AttributeList : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, long, int>)&SetInt,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, long*, int>)&GetInt,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, double, int>)&SetFloat,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, double*, int>)&GetFloat,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, char*, int>)&SetString,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, char*, uint, int>)&GetString,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, void*, uint, int>)&SetBinary,
            (IntPtr)(delegate* unmanaged<IntPtr, byte*, void**, uint*, int>)&GetBinary);
        private readonly Dictionary<string, object> _values = new();
        private readonly List<IntPtr> _blobs = new(); // binary values handed out must stay put until the list is freed

        public AttributeList() : base(VTable, Iid.IAttributeList) { }

        protected override void Free()
        {
            foreach (var blob in _blobs) Marshal.FreeHGlobal(blob);
        }

        private static string Key(byte* id) => Encoding.UTF8.GetString(Utf8(id));
        private static bool TryGet<T>(IntPtr self, byte* id, out T value)
        {
            if (Of<AttributeList>(self)._values.TryGetValue(Key(id), out var v) && v is T t) { value = t; return true; }
            value = default!;
            return false;
        }

        [UnmanagedCallersOnly] private static int SetInt(IntPtr self, byte* id, long value) { Of<AttributeList>(self)._values[Key(id)] = value; return 0; }
        [UnmanagedCallersOnly] private static int GetInt(IntPtr self, byte* id, long* value) { if (!TryGet(self, id, out long v)) return 1; *value = v; return 0; }
        [UnmanagedCallersOnly] private static int SetFloat(IntPtr self, byte* id, double value) { Of<AttributeList>(self)._values[Key(id)] = value; return 0; }
        [UnmanagedCallersOnly] private static int GetFloat(IntPtr self, byte* id, double* value) { if (!TryGet(self, id, out double v)) return 1; *value = v; return 0; }

        [UnmanagedCallersOnly]
        private static int SetString(IntPtr self, byte* id, char* text)
        {
            Of<AttributeList>(self)._values[Key(id)] = new string(text);
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int GetString(IntPtr self, byte* id, char* buffer, uint sizeInBytes)
        {
            if (!TryGet(self, id, out string s) || sizeInBytes < 2) return 1;
            int n = Math.Min(s.Length, (int)(sizeInBytes / 2) - 1);
            s.AsSpan(0, n).CopyTo(new Span<char>(buffer, n));
            buffer[n] = '\0';
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int SetBinary(IntPtr self, byte* id, void* data, uint size)
        {
            var list = Of<AttributeList>(self);
            IntPtr copy = Marshal.AllocHGlobal((int)Math.Max(size, 1));
            Buffer.MemoryCopy(data, (void*)copy, size, size);
            list._blobs.Add(copy);
            list._values[Key(id)] = (copy, size);
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int GetBinary(IntPtr self, byte* id, void** data, uint* size)
        {
            if (!TryGet(self, id, out (IntPtr Data, uint Size) blob)) return 1;
            *data = (void*)blob.Data;
            *size = blob.Size;
            return 0;
        }
    }

    /// <summary>IParameterChanges for one process call: the latest value of each parameter edited in the plugin's window.</summary>
    internal sealed unsafe class ParameterChanges : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, int>)&GetParameterCount,
            (IntPtr)(delegate* unmanaged<IntPtr, int, IntPtr>)&GetParameterData,
            (IntPtr)(delegate* unmanaged<IntPtr, uint*, int*, IntPtr>)&AddParameterData);
        private readonly List<ParamQueue> _queues = new();
        private int _count;

        public ParameterChanges() : base(VTable, Iid.IParameterChanges) { }

        /// <summary>Audio thread: replaces last block's changes with everything queued since.</summary>
        public void Load(ConcurrentQueue<(uint Id, double Value)> edits)
        {
            _count = 0;
            while (edits.TryDequeue(out var edit)) Queue(edit.Id).Value = edit.Value;
        }

        private ParamQueue Queue(uint id)
        {
            for (int i = 0; i < _count; i++) if (_queues[i].Id == id) return _queues[i];
            if (_count == _queues.Count) _queues.Add(new ParamQueue());
            var q = _queues[_count++];
            q.Id = id;
            return q;
        }

        [UnmanagedCallersOnly] private static int GetParameterCount(IntPtr self) => Of<ParameterChanges>(self)._count;

        [UnmanagedCallersOnly]
        private static IntPtr GetParameterData(IntPtr self, int index)
        {
            var c = Of<ParameterChanges>(self);
            return index >= 0 && index < c._count ? c._queues[index].Ptr : IntPtr.Zero;
        }

        [UnmanagedCallersOnly]
        private static IntPtr AddParameterData(IntPtr self, uint* id, int* index)
        {
            var c = Of<ParameterChanges>(self);
            var q = c.Queue(*id);
            *index = c._queues.IndexOf(q);
            return q.Ptr;
        }
    }

    /// <summary>IParamValueQueue holding a single point at the start of the block.</summary>
    internal sealed unsafe class ParamQueue : NativeObject
    {
        private static readonly IntPtr VTable = Table(Unknown0, Unknown1, Unknown2,
            (IntPtr)(delegate* unmanaged<IntPtr, uint>)&GetParameterId,
            (IntPtr)(delegate* unmanaged<IntPtr, int>)&GetPointCount,
            (IntPtr)(delegate* unmanaged<IntPtr, int, int*, double*, int>)&GetPoint,
            (IntPtr)(delegate* unmanaged<IntPtr, int, double, int*, int>)&AddPoint);
        public uint Id;
        public double Value;

        public ParamQueue() : base(VTable, Iid.IParamValueQueue) { }

        [UnmanagedCallersOnly] private static uint GetParameterId(IntPtr self) => Of<ParamQueue>(self).Id;
        [UnmanagedCallersOnly] private static int GetPointCount(IntPtr self) => 1;

        [UnmanagedCallersOnly]
        private static int GetPoint(IntPtr self, int index, int* offset, double* value)
        {
            if (index != 0) return 1;
            *offset = 0;
            *value = Of<ParamQueue>(self).Value;
            return 0;
        }

        [UnmanagedCallersOnly]
        private static int AddPoint(IntPtr self, int offset, double value, int* index)
        {
            Of<ParamQueue>(self).Value = value;
            *index = 0;
            return 0;
        }
    }
}
