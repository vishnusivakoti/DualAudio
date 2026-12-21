using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualBluetoothPOC;

/// <summary>
/// Captures live audio rendered to a chosen Windows endpoint (e.g. Speaker or a virtual cable)
/// using NAudio WasapiLoopbackCapture. Rejects capturing any configured output headphone to
/// prevent acoustic/digital feedback loops.
/// </summary>
public sealed class LoopbackAudioSource : IAudioSource
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDevice _captureDevice;
    private readonly WasapiLoopbackCapture _capture;
    private readonly LiveFloatRingBuffer _ring;
    private readonly float[] _scratch;
    private bool _disposed;

    public LoopbackAudioSource(AudioConfig config)
    {
        var active = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        MMDevice? selected;

        if (!string.IsNullOrWhiteSpace(config.LoopbackDeviceName))
        {
            selected = active.FirstOrDefault(d =>
                d.FriendlyName.Contains(config.LoopbackDeviceName, StringComparison.OrdinalIgnoreCase));
        }
        else
        {
            selected = _enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }

        if (selected == null)
        {
            throw new InvalidOperationException(
                $"Loopback endpoint '{config.LoopbackDeviceName}' not found among active render devices.");
        }

        // Prevent feedback loop: never capture from one of our own output earbuds
        bool collidesWithOutput = config.Devices.Any(d =>
            selected.FriendlyName.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
        if (collidesWithOutput)
        {
            throw new InvalidOperationException(
                $"Loopback source '{selected.FriendlyName}' matches one of your output devices! " +
                "Choose a different endpoint (e.g. Speaker or virtual cable) to avoid a feedback loop.");
        }

        _captureDevice = selected;
        _capture = new WasapiLoopbackCapture(_captureDevice);
        var fmt = _capture.WaveFormat;

        // Ring buffer holds ~1 second of captured live audio
        _ring = new LiveFloatRingBuffer(fmt.SampleRate * fmt.Channels);
        _scratch = new float[fmt.SampleRate * fmt.Channels / 4];

        _capture.DataAvailable += (_, e) =>
        {
            if (e.BytesRecorded == 0) return;
            int samples = LiveFloatRingBuffer.ConvertBytesToFloats(e.Buffer, e.BytesRecorded, fmt, _scratch);
            if (samples > 0)
                _ring.Write(_scratch, samples);
        };

        _capture.RecordingStopped += (_, e) =>
        {
            if (e.Exception != null)
                Console.WriteLine($"Loopback capture error: {e.Exception.Message}");
        };

        Description = $"Endpoint Loopback ({_captureDevice.FriendlyName})";
    }

    public string Description { get; }
    public WaveFormat WaveFormat => _capture.WaveFormat;
    public bool IsLive => true;
    public int BufferedSamples => _ring.BufferedSamples;
    public long DroppedSamples => _ring.DroppedSamples;

    public void Start() => _capture.StartRecording();

    public void Stop()
    {
        if (_capture.CaptureState != CaptureState.Stopped)
            _capture.StopRecording();
    }

    public int Read(float[] buffer, int offset, int count) => _ring.Read(buffer, offset, count);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
        _capture.Dispose();
        _captureDevice.Dispose();
        _enumerator.Dispose();
    }
}
