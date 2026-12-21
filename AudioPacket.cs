namespace DualBluetoothPOC;

/// <summary>
/// Immutable decoded PCM audio packet shared safely across all device queues.
/// </summary>
public sealed class AudioPacket
{
    public long Id { get; }
    public float[] Samples { get; }
    public int SampleCount { get; }
    public int FrameCount { get; }
    public bool IsProbe { get; }
    public bool IsFirstMusic { get; }

    public AudioPacket(
        long id,
        float[] samples,
        int sampleCount,
        int frameCount,
        bool isProbe = false,
        bool isFirstMusic = false)
    {
        Id = id;
        Samples = samples;
        SampleCount = sampleCount;
        FrameCount = frameCount;
        IsProbe = isProbe;
        IsFirstMusic = isFirstMusic;
    }

    public static AudioPacket CreateSilence(long id, int frames, int channels, bool isProbe = false)
    {
        int totalSamples = frames * channels;
        return new AudioPacket(id, new float[totalSamples], totalSamples, frames, isProbe, isFirstMusic: false);
    }
}
