using NAudio.Wave;

namespace DualBluetoothPOC;

/// <summary>
/// Common audio source abstraction for PacketEngine (local file, endpoint loopback,
/// or Windows 11 per-process / system-excluding-self loopback).
/// </summary>
public interface IAudioSource : IDisposable
{
    string Description { get; }
    WaveFormat WaveFormat { get; }
    bool IsLive { get; }
    int BufferedSamples { get; }

    void Start();
    void Stop();

    /// <summary>
    /// Reads up to <paramref name="count"/> interleaved float samples.
    /// File sources return 0 at EOF; live sources pad with silence instead of returning 0.
    /// </summary>
    int Read(float[] buffer, int offset, int count);
}
