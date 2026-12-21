using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;
using NAudio.Wave;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace DualBluetoothPOC;

/// <summary>
/// Captures live audio using Windows 10/11 Process Loopback API (ActivateAudioInterfaceAsync):
///   - ProcessName = "system" or empty -> EXCLUDE our own PID (captures all other system audio, no feedback loop!)
///   - ProcessName = "brave" / "chrome" / "spotify" / etc. -> INCLUDE that app's process tree only.
/// </summary>
public sealed class ProcessLoopbackAudioSource : IAudioSource
{
    private const string VirtualAudioDeviceProcessLoopback = "VAD\\Process_Loopback";
    private const uint AudioClientActivationTypeProcessLoopback = 1;
    private const uint ProcessLoopbackModeIncludeTargetProcessTree = 0;
    private const uint ProcessLoopbackModeExcludeTargetProcessTree = 1;
    private const ushort VtBlob = 65;

    private readonly AudioClient _audioClient;
    private readonly AudioCaptureClient _captureClient;
    private readonly EventWaitHandle _sampleReadyEvent;
    private readonly LiveFloatRingBuffer _ring;
    private readonly float[] _scratch;
    private readonly byte[] _rawScratch;
    private readonly int _bytesPerFrame;

    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private bool _disposed;

    public ProcessLoopbackAudioSource(AudioConfig config)
    {
        bool excludeSelf = string.IsNullOrWhiteSpace(config.ProcessName) ||
                           config.ProcessName.Equals("system", StringComparison.OrdinalIgnoreCase);

        uint targetPid;
        uint mode;
        if (excludeSelf)
        {
            targetPid = (uint)Environment.ProcessId;
            mode = ProcessLoopbackModeExcludeTargetProcessTree;
            Description = $"System Process Loopback (excluding self PID {targetPid})";
        }
        else
        {
            var proc = FindRootProcess(config.ProcessName)
                ?? throw new InvalidOperationException(
                    $"No running process matching '{config.ProcessName}' was found. Start that app first.");
            targetPid = (uint)proc.Id;
            mode = ProcessLoopbackModeIncludeTargetProcessTree;
            Description = $"App Process Loopback ({proc.ProcessName}, PID {targetPid})";
        }

        // Request target format directly (GetMixFormat is unsupported on virtual process loopback devices)
        WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(config.TargetSampleRate, config.TargetChannels);
        _bytesPerFrame = WaveFormat.BlockAlign;

        var nativeClient = ActivateProcessLoopback(targetPid, mode);
        _audioClient = new AudioClient(nativeClient);

        _sampleReadyEvent = new EventWaitHandle(false, EventResetMode.AutoReset);

        var flags = AudioClientStreamFlags.Loopback |
                    AudioClientStreamFlags.EventCallback |
                    AudioClientStreamFlags.AutoConvertPcm |
                    AudioClientStreamFlags.SrcDefaultQuality;

        _audioClient.Initialize(
            AudioClientShareMode.Shared,
            flags,
            bufferDuration: 0,
            periodicity: 0,
            waveFormat: WaveFormat,
            audioSessionGuid: Guid.Empty);

        _audioClient.SetEventHandle(_sampleReadyEvent.SafeWaitHandle.DangerousGetHandle());
        _captureClient = _audioClient.AudioCaptureClient;

        int ringSamples = WaveFormat.SampleRate * WaveFormat.Channels; // ~1 s cap
        _ring = new LiveFloatRingBuffer(ringSamples);
        _scratch = new float[ringSamples / 4];
        _rawScratch = new byte[_scratch.Length * sizeof(float)];
    }

    public string Description { get; }
    public WaveFormat WaveFormat { get; }
    public bool IsLive => true;
    public int BufferedSamples => _ring.BufferedSamples;
    public long DroppedSamples => _ring.DroppedSamples;

    public void Start()
    {
        if (_captureTask != null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;

        _audioClient.Start();
        _captureTask = Task.Run(() => CaptureLoop(token), token);
    }

    public void Stop()
    {
        if (_cts == null) return;
        _cts.Cancel();
        _sampleReadyEvent.Set();

        try
        {
            _captureTask?.Wait(1000);
        }
        catch (AggregateException)
        {
            // Expected on cancellation
        }

        try
        {
            _audioClient.Stop();
        }
        catch
        {
            // Ignore stop errors if already stopped/disposed
        }

        _cts.Dispose();
        _cts = null;
        _captureTask = null;
    }

    public int Read(float[] buffer, int offset, int count) => _ring.Read(buffer, offset, count);

    private void CaptureLoop(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            _sampleReadyEvent.WaitOne(50);
            if (token.IsCancellationRequested) break;

            int packetFrames = _captureClient.GetNextPacketSize();
            while (packetFrames > 0 && !token.IsCancellationRequested)
            {
                IntPtr dataPtr = _captureClient.GetBuffer(out int framesAvailable, out AudioClientBufferFlags flags);
                try
                {
                    if (framesAvailable > 0)
                    {
                        int samples = framesAvailable * WaveFormat.Channels;
                        int bytes = framesAvailable * _bytesPerFrame;

                        if ((flags & AudioClientBufferFlags.Silent) != 0 || dataPtr == IntPtr.Zero)
                        {
                            int remaining = samples;
                            while (remaining > 0)
                            {
                                int toZero = Math.Min(remaining, _scratch.Length);
                                Array.Clear(_scratch, 0, toZero);
                                _ring.Write(_scratch, toZero);
                                remaining -= toZero;
                            }
                        }
                        else
                        {
                            int offset = 0;
                            while (offset < bytes)
                            {
                                int chunkBytes = Math.Min(bytes - offset, _rawScratch.Length);
                                Marshal.Copy(IntPtr.Add(dataPtr, offset), _rawScratch, 0, chunkBytes);
                                int chunkSamples = chunkBytes / sizeof(float);
                                Buffer.BlockCopy(_rawScratch, 0, _scratch, 0, chunkBytes);
                                _ring.Write(_scratch, chunkSamples);
                                offset += chunkBytes;
                            }
                        }
                    }
                }
                finally
                {
                    _captureClient.ReleaseBuffer(framesAvailable);
                }

                packetFrames = _captureClient.GetNextPacketSize();
            }
        }
    }

    private static Process? FindRootProcess(string processName)
    {
        string cleanName = processName.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? processName[..^4]
            : processName;

        var candidates = Process.GetProcessesByName(cleanName);
        if (candidates.Length == 0) return null;

        // Prefer the oldest process in the group (for browsers/Electron apps this is the root process
        // whose tree includes the audio service subprocess).
        Process? chosen = null;
        DateTime earliest = DateTime.MaxValue;

        foreach (var p in candidates)
        {
            try
            {
                if (p.StartTime < earliest)
                {
                    earliest = p.StartTime;
                    chosen = p;
                }
            }
            catch
            {
                chosen ??= p;
            }
        }

        return chosen;
    }

    private static IAudioClient ActivateProcessLoopback(uint targetPid, uint mode)
    {
        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationTypeProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = targetPid,
                ProcessLoopbackMode = mode
            }
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr paramsPtr = Marshal.AllocCoTaskMem(paramsSize);
        try
        {
            Marshal.StructureToPtr(activationParams, paramsPtr, fDeleteOld: false);

            var propVariant = new PropVariantBlob
            {
                Vt = VtBlob,
                CbSize = (uint)paramsSize,
                PBlobData = paramsPtr
            };

            var handler = new CompletionHandler();
            Guid iidAudioClient = typeof(IAudioClient).GUID;

            int hr = ActivateAudioInterfaceAsync(
                VirtualAudioDeviceProcessLoopback,
                iidAudioClient,
                ref propVariant,
                handler,
                out _);

            Marshal.ThrowExceptionForHR(hr);
            return handler.WaitForClient(TimeSpan.FromSeconds(5));
        }
        finally
        {
            Marshal.FreeCoTaskMem(paramsPtr);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _captureClient.Dispose();
        _audioClient.Dispose();
        _sampleReadyEvent.Dispose();
    }

    // ---------------- Native Windows Interop ----------------

    [DllImport("mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int ActivateAudioInterfaceAsync(
        [MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        ref PropVariantBlob activationParams,
        [MarshalAs(UnmanagedType.Interface)] IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientProcessLoopbackParams
    {
        public uint TargetProcessId;
        public uint ProcessLoopbackMode;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioClientActivationParams
    {
        public uint ActivationType;
        public AudioClientProcessLoopbackParams ProcessLoopbackParams;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariantBlob
    {
        public ushort Vt;
        public ushort Reserved1;
        public ushort Reserved2;
        public ushort Reserved3;
        public uint CbSize;
        public IntPtr PBlobData;
    }

    [ComImport]
    [Guid("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject { }

    [ComVisible(true)]
    private sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler, IAgileObject
    {
        private readonly ManualResetEventSlim _done = new(false);
        private int _activateResult;
        private object? _activatedInterface;

        public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
        {
            activateOperation.GetActivateResult(out _activateResult, out _activatedInterface);
            _done.Set();
        }

        public IAudioClient WaitForClient(TimeSpan timeout)
        {
            if (!_done.Wait(timeout))
                throw new TimeoutException("Timed out activating Windows process loopback audio interface.");

            Marshal.ThrowExceptionForHR(_activateResult);
            return _activatedInterface as IAudioClient
                ?? throw new InvalidOperationException("Process loopback activation did not return IAudioClient.");
        }
    }
}
