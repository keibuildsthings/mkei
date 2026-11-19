using System;
using System.Runtime.InteropServices;
using System.Threading;

namespace MKei
{
    /// <summary>
    /// Captures only the audio rendered by one process (and its child processes), via the
    /// documented process-loopback API (ActivateAudioInterfaceAsync +
    /// AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK, Windows 10 2004+). Capture works no
    /// matter which device the process renders to, including VB-CABLE (checked by hand on
    /// this machine).
    /// x64 only: the PropVariantBlob layout below assumes 8-byte pointers.
    /// </summary>
    public sealed class ProcessLoopbackCapture : IDisposable
    {
        /// <summary>Capture format: 16-bit PCM stereo. The loopback client can't report or negotiate a format.</summary>
        public const int SampleRate = 48000;
        private const short BitsPerSample = 16;
        private const short Channels = 2;
        private const short BytesPerFrame = Channels * BitsPerSample / 8;

        /// <summary>Raised on the capture thread with raw PCM. The buffer is reused - copy it before returning.</summary>
        public event Action<byte[], int>? DataAvailable;

        /// <summary>Raised on the capture thread if activation or capture fails.</summary>
        public event Action<Exception>? Failed;

        private const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";
        private const uint AUDCLNT_STREAMFLAGS_LOOPBACK = 0x00020000;
        private const uint AUDCLNT_SHAREMODE_SHARED = 0;
        private const uint AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK = 1;
        private const uint PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE = 0;
        private const ushort VT_BLOB = 65;

        private static readonly Guid IID_IAudioClient = new Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");
        private static readonly Guid IID_IAudioCaptureClient = new Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317");

        private readonly uint _processId;
        private Thread? _captureThread;
        private volatile bool _stopRequested;
        private byte[] _buffer = new byte[SampleRate / 10 * BytesPerFrame]; // grows if a packet is ever bigger

        public ProcessLoopbackCapture(uint processId) => _processId = processId;

        public void Start()
        {
            // Activation's callback arrives on an MTA worker thread, so activation and the
            // read loop both run on their own MTA thread instead of the WinForms STA thread.
            _stopRequested = false;
            _captureThread = new Thread(CaptureThreadProc) { IsBackground = true, Name = $"Loopback {_processId}" };
            _captureThread.SetApartmentState(ApartmentState.MTA);
            _captureThread.Start();
        }

        public void Dispose()
        {
            _stopRequested = true;
            _captureThread?.Join(2000);
            _captureThread = null;
        }

        private void CaptureThreadProc()
        {
            IAudioClient? audioClient = null;
            IAudioCaptureClient? captureClient = null;
            IntPtr formatPtr = IntPtr.Zero;
            try
            {
                audioClient = Activate();

                formatPtr = Marshal.AllocHGlobal(18); // WAVEFORMATEX, PCM
                Marshal.WriteInt16(formatPtr, 0, 1);
                Marshal.WriteInt16(formatPtr, 2, Channels);
                Marshal.WriteInt32(formatPtr, 4, SampleRate);
                Marshal.WriteInt32(formatPtr, 8, SampleRate * BytesPerFrame);
                Marshal.WriteInt16(formatPtr, 12, BytesPerFrame);
                Marshal.WriteInt16(formatPtr, 14, BitsPerSample);
                Marshal.WriteInt16(formatPtr, 16, 0);

                audioClient.Initialize(AUDCLNT_SHAREMODE_SHARED, AUDCLNT_STREAMFLAGS_LOOPBACK, 0, 0, formatPtr, IntPtr.Zero);
                audioClient.GetService(IID_IAudioCaptureClient, out object captureService);
                captureClient = (IAudioCaptureClient)captureService;
                audioClient.Start();

                while (!_stopRequested)
                {
                    captureClient.GetNextPacketSize(out uint packetFrames);
                    if (packetFrames == 0)
                    {
                        Thread.Sleep(10); // ponytail: 10ms poll; switch to event-driven capture if wakeups show up in a profile
                        continue;
                    }

                    captureClient.GetBuffer(out IntPtr data, out uint frames, out uint flags, out _, out _);
                    int bytes = (int)frames * BytesPerFrame;
                    if (_buffer.Length < bytes) _buffer = new byte[bytes];
                    if ((flags & 0x1) != 0 || data == IntPtr.Zero) // AUDCLNT_BUFFERFLAGS_SILENT
                        Array.Clear(_buffer, 0, bytes);
                    else
                        Marshal.Copy(data, _buffer, 0, bytes);
                    captureClient.ReleaseBuffer(frames);

                    DataAvailable?.Invoke(_buffer, bytes);
                }

                audioClient.Stop();
            }
            catch (Exception ex)
            {
                Failed?.Invoke(ex);
            }
            finally
            {
                if (captureClient != null) Marshal.ReleaseComObject(captureClient);
                if (audioClient != null) Marshal.ReleaseComObject(audioClient);
                if (formatPtr != IntPtr.Zero) Marshal.FreeHGlobal(formatPtr);
            }
        }

        private IAudioClient Activate()
        {
            var activationParams = new AUDIOCLIENT_ACTIVATION_PARAMS
            {
                ActivationType = AUDIOCLIENT_ACTIVATION_TYPE_PROCESS_LOOPBACK,
                ProcessLoopbackParams = new AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
                {
                    TargetProcessId = _processId,
                    ProcessLoopbackMode = PROCESS_LOOPBACK_MODE_INCLUDE_TARGET_PROCESS_TREE
                }
            };

            IntPtr paramsPtr = Marshal.AllocHGlobal(Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>());
            IntPtr propVariantPtr = Marshal.AllocHGlobal(Marshal.SizeOf<PropVariantBlob>());
            try
            {
                Marshal.StructureToPtr(activationParams, paramsPtr, false);
                Marshal.StructureToPtr(new PropVariantBlob
                {
                    vt = VT_BLOB,
                    cbSize = (uint)Marshal.SizeOf<AUDIOCLIENT_ACTIVATION_PARAMS>(),
                    pBlobData = paramsPtr
                }, propVariantPtr, false);

                using var completion = new ActivationCompletionHandler();
                Marshal.ThrowExceptionForHR(ActivateAudioInterfaceAsync(
                    VirtualAudioDeviceProcessLoopback, IID_IAudioClient, propVariantPtr, completion,
                    out IActivateAudioInterfaceAsyncOperation asyncOp));

                var client = (IAudioClient)completion.WaitForResult();
                Marshal.ReleaseComObject(asyncOp);
                return client;
            }
            finally
            {
                Marshal.FreeHGlobal(paramsPtr);
                Marshal.FreeHGlobal(propVariantPtr);
            }
        }

        // ---------------- P/Invoke + COM plumbing ----------------

        [DllImport("Mmdevapi.dll", PreserveSig = true)]
        private static extern int ActivateAudioInterfaceAsync(
            [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
            [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
            IntPtr activationParams,
            IActivateAudioInterfaceCompletionHandler completionHandler,
            out IActivateAudioInterfaceAsyncOperation activationOperation);

        [ComImport]
        [Guid("41D949AB-9862-444A-80F6-C261334DA5EB")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceCompletionHandler
        {
            void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation);
        }

        [ComImport]
        [Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IActivateAudioInterfaceAsyncOperation
        {
            void GetActivateResult(out int activateResult, [MarshalAs(UnmanagedType.IUnknown)] out object activatedInterface);
        }

        // Vtable order for IAudioClient is fixed since Windows Vista and is
        // used identically across every WASAPI sample; unlike IPolicyConfig
        // this one is fully documented and stable:
        // https://learn.microsoft.com/en-us/windows/win32/api/audioclient/nn-audioclient-iaudioclient
        [ComImport]
        [Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioClient
        {
            void Initialize(uint shareMode, uint streamFlags, long bufferDuration, long periodicity, IntPtr pFormat, IntPtr audioSessionGuid);
            void GetBufferSize(out uint bufferFrameCount);
            void GetStreamLatency(out long latency);
            void GetCurrentPadding(out uint currentPadding);
            void IsFormatSupported(uint shareMode, IntPtr pFormat, out IntPtr closestMatch);
            void GetMixFormat(out IntPtr deviceFormat);
            void GetDevicePeriod(out long defaultDevicePeriod, out long minimumDevicePeriod);
            void Start();
            void Stop();
            void Reset();
            void SetEventHandle(IntPtr eventHandle);
            void GetService([MarshalAs(UnmanagedType.LPStruct)] Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
        }

        [ComImport]
        [Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317")]
        [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
        private interface IAudioCaptureClient
        {
            void GetBuffer(out IntPtr dataBuffer, out uint numFramesToRead, out uint flags, out ulong devicePosition, out ulong qpcPosition);
            void ReleaseBuffer(uint numFramesRead);
            void GetNextPacketSize(out uint numFramesInNextPacket);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS
        {
            public uint TargetProcessId;
            public uint ProcessLoopbackMode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct AUDIOCLIENT_ACTIVATION_PARAMS
        {
            public uint ActivationType;
            public AUDIOCLIENT_PROCESS_LOOPBACK_PARAMS ProcessLoopbackParams;
        }

        // PROPVARIANT restricted to the VT_BLOB case, x64 layout only
        // (8-byte header + 4-byte cbSize + 4-byte pad + 8-byte pointer = 24 bytes).
        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariantBlob
        {
            [FieldOffset(0)] public ushort vt;
            [FieldOffset(8)] public uint cbSize;
            [FieldOffset(16)] public IntPtr pBlobData;
        }

        /// <summary>
        /// Implements IActivateAudioInterfaceCompletionHandler and blocks the
        /// calling thread until Windows invokes the callback.
        /// </summary>
        [ComVisible(true)]
        private sealed class ActivationCompletionHandler : IActivateAudioInterfaceCompletionHandler, IDisposable
        {
            private readonly ManualResetEventSlim _completed = new(false);
            private object? _result;
            private Exception? _error;

            public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
            {
                try
                {
                    activateOperation.GetActivateResult(out int hr, out object activatedInterface);
                    if (hr != 0)
                        _error = Marshal.GetExceptionForHR(hr);
                    else
                        _result = activatedInterface;
                }
                catch (Exception ex)
                {
                    _error = ex;
                }
                finally
                {
                    _completed.Set();
                }
            }

            public object WaitForResult()
            {
                if (!_completed.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Timed out waiting for process loopback activation.");
                if (_error != null)
                    throw _error;
                return _result!;
            }

            public void Dispose() => _completed.Dispose();
        }
    }
}
