using NAudio.Wave;

namespace DualBluetoothPOC;

/// <summary>
/// Reads a local audio file (MP3, WAV, etc.) once via NAudio AudioFileReader.
/// </summary>
public sealed class FileAudioSource : IAudioSource
{
    private readonly AudioFileReader _reader;
    private bool _disposed;

    public FileAudioSource(string filePath)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException($"Audio file '{filePath}' was not found.", filePath);

        _reader = new AudioFileReader(filePath);
        Description = $"File ({filePath})";
    }

    public string Description { get; }
    public WaveFormat WaveFormat => _reader.WaveFormat;
    public bool IsLive => false;
    public int BufferedSamples => int.MaxValue;

    public void Start() { }

    public void Stop() { }

    public int Read(float[] buffer, int offset, int count) => _reader.Read(buffer, offset, count);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reader.Dispose();
    }
}
