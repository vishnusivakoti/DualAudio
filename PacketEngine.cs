using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DualBluetoothPOC;

/// <summary>
/// Decode-once producer that slices audio into shared immutable PCM packets,
/// dynamically adjusts packet size along the configured ladder, and enqueues
/// each packet into every device's InsertEngine queue.
/// </summary>
public sealed class PacketEngine : IDisposable
{
    private readonly AudioConfig _config;
    private readonly IReadOnlyList<InsertEngine> _targets;
    private readonly AudioFileReader _reader;
    private readonly ISampleProvider _source;
    private readonly long _maxBufferFrames;
    private readonly List<AudioPacket> _startupPackets = [];

    private long _nextPacketId = 1;
    private long _packetsSent;
    private int _ladderIndex;
    private bool _disposed;

    public PacketEngine(AudioConfig config, IReadOnlyList<InsertEngine> targets)
    {
        if (!File.Exists(config.AudioFile))
            throw new FileNotFoundException($"Audio file '{config.AudioFile}' was not found.", config.AudioFile);

        _config = config;
        _targets = targets;
        _maxBufferFrames = (long)config.TargetSampleRate * config.MaxBufferMs / 1000L;

        _reader = new AudioFileReader(config.AudioFile);
        SourceWaveFormat = _reader.WaveFormat;

        ISampleProvider pipeline = _reader;
        if (config.TargetChannels == 2 && pipeline.WaveFormat.Channels == 1)
            pipeline = pipeline.ToStereo();

        if (pipeline.WaveFormat.SampleRate != config.TargetSampleRate)
        {
            pipeline = new WdlResamplingSampleProvider(pipeline, config.TargetSampleRate);
            WasResampled = true;
        }

        _source = pipeline;
    }

    public WaveFormat SourceWaveFormat { get; }
    public bool WasResampled { get; }
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    public int ActivePacketSizeMs => _config.PacketSizeLadderMs[Volatile.Read(ref _ladderIndex)];
    public int LadderIndex => Volatile.Read(ref _ladderIndex);
    public IReadOnlyList<AudioPacket> StartupPackets => _startupPackets;

    /// <summary>
    /// Pre-decodes initial packets before probing so Packet #1 is ready immediately after ACK.
    /// </summary>
    public void PredecodeStartup()
    {
        _startupPackets.Clear();
        for (int i = 0; i < _config.PredecodePackets; i++)
        {
            var pkt = ReadNextPacket(_config.InitialPacketMs);
            if (pkt == null) break;
            _startupPackets.Add(pkt);
        }
    }

    /// <summary>
    /// Enqueues the pre-decoded startup packets into every device queue right after alignment.
    /// </summary>
    public void FlushStartupPackets()
    {
        foreach (var pkt in _startupPackets)
            EnqueueToAll(pkt);
    }

    /// <summary>
    /// Advances to the next larger packet size in PacketSizeLadderMs.
    /// Returns true if the packet size changed.
    /// </summary>
    public bool TryStepUpPacketSize(out int newSizeMs)
    {
        int current = Volatile.Read(ref _ladderIndex);
        if (current < _config.PacketSizeLadderMs.Length - 1)
        {
            int next = current + 1;
            Volatile.Write(ref _ladderIndex, next);
            newSizeMs = _config.PacketSizeLadderMs[next];
            return true;
        }

        newSizeMs = _config.PacketSizeLadderMs[current];
        return false;
    }

    /// <summary>
    /// Drops packet size back to the smallest entry in PacketSizeLadderMs.
    /// </summary>
    public bool TryResetPacketSize(out int newSizeMs)
    {
        int current = Volatile.Read(ref _ladderIndex);
        if (current > 0)
        {
            Volatile.Write(ref _ladderIndex, 0);
            newSizeMs = _config.PacketSizeLadderMs[0];
            return true;
        }

        newSizeMs = _config.PacketSizeLadderMs[0];
        return false;
    }

    /// <summary>
    /// Runs the decode-once fan-out loop until end of file or cancellation.
    /// </summary>
    public Task StartAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                // Duration-based back-pressure across all target queues
                if (AnyQueueFull())
                {
                    Thread.Sleep(5);
                    continue;
                }

                int packetMs = ActivePacketSizeMs;
                var packet = ReadNextPacket(packetMs);
                if (packet == null)
                {
                    Console.WriteLine("PacketEngine: reached end of audio file.");
                    break;
                }

                EnqueueToAll(packet);
            }
        }, cancellationToken);
    }

    private bool AnyQueueFull()
    {
        for (int i = 0; i < _targets.Count; i++)
        {
            if (_targets[i].BufferedFrames >= _maxBufferFrames)
                return true;
        }
        return false;
    }

    private void EnqueueToAll(AudioPacket packet)
    {
        for (int i = 0; i < _targets.Count; i++)
            _targets[i].Enqueue(packet);

        Interlocked.Increment(ref _packetsSent);
    }

    private AudioPacket? ReadNextPacket(int packetMs)
    {
        int frames = _config.TargetSampleRate * packetMs / 1000;
        int floatsPerPacket = frames * _config.TargetChannels;
        var pcm = new float[floatsPerPacket];
        int totalRead = 0;

        while (totalRead < floatsPerPacket)
        {
            int n = _source.Read(pcm, totalRead, floatsPerPacket - totalRead);
            if (n == 0) break;
            totalRead += n;
        }

        if (totalRead == 0)
            return null;

        long id = _nextPacketId++;
        int framesRead = totalRead / _config.TargetChannels;
        return new AudioPacket(id, pcm, totalRead, framesRead, isProbe: false, isFirstMusic: id == 1);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _reader.Dispose();
    }
}
