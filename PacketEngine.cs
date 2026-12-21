using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace DualBluetoothPOC;

/// <summary>
/// Decode-once / capture-once producer that slices audio into shared immutable PCM packets,
/// dynamically adjusts packet size for file playback (or holds low-latency packets for live
/// sources), and enqueues each packet into every device's InsertEngine queue.
/// </summary>
public sealed class PacketEngine : IDisposable
{
    private readonly AudioConfig _config;
    private readonly IReadOnlyList<InsertEngine> _targets;
    private readonly IAudioSource _audioSource;
    private readonly ISampleProvider _source;
    private readonly long _maxBufferFrames;
    private readonly List<AudioPacket> _startupPackets = [];

    private long _nextPacketId = 1;
    private long _packetsSent;
    private int _ladderIndex;
    private bool _disposed;

    public PacketEngine(AudioConfig config, IAudioSource audioSource, IReadOnlyList<InsertEngine> targets)
    {
        _config = config;
        _audioSource = audioSource;
        _targets = targets;

        int bufferLimitMs = audioSource.IsLive ? config.LiveMaxBufferMs : config.MaxBufferMs;
        _maxBufferFrames = (long)config.TargetSampleRate * bufferLimitMs / 1000L;
        SourceWaveFormat = audioSource.WaveFormat;

        ISampleProvider pipeline = new AudioSourceSampleProvider(audioSource);
        if (config.TargetChannels == 2 && pipeline.WaveFormat.Channels == 1)
            pipeline = pipeline.ToStereo();

        if (pipeline.WaveFormat.SampleRate != config.TargetSampleRate)
        {
            pipeline = new WdlResamplingSampleProvider(pipeline, config.TargetSampleRate);
            WasResampled = true;
        }

        _source = pipeline;
    }

    public string SourceDescription => _audioSource.Description;
    public WaveFormat SourceWaveFormat { get; }
    public bool WasResampled { get; }
    public bool IsLive => _audioSource.IsLive;
    public long PacketsSent => Interlocked.Read(ref _packetsSent);
    public int ActivePacketSizeMs => IsLive
        ? _config.LivePacketSizeMs
        : _config.PacketSizeLadderMs[Volatile.Read(ref _ladderIndex)];

    /// <summary>
    /// Pre-decodes initial packets for file mode before probing.
    /// For live sources, queues one small silent lead packet so Packet #1 timestamp stays clean.
    /// </summary>
    public void PredecodeStartup()
    {
        _startupPackets.Clear();
        if (IsLive)
        {
            int frames = _config.TargetSampleRate * _config.InitialPacketMs / 1000;
            int totalSamples = frames * _config.TargetChannels;
            _startupPackets.Add(new AudioPacket(
                _nextPacketId++,
                new float[totalSamples],
                totalSamples,
                frames,
                isProbe: false,
                isFirstMusic: true));
            return;
        }

        for (int i = 0; i < _config.PredecodePackets; i++)
        {
            var pkt = ReadNextPacket(_config.InitialPacketMs);
            if (pkt == null) break;
            _startupPackets.Add(pkt);
        }
    }

    /// <summary>
    /// Starts live capture (if applicable) and flushes startup packets immediately after ACK alignment.
    /// </summary>
    public void StartSourceAndFlushStartup()
    {
        _audioSource.Start();
        foreach (var pkt in _startupPackets)
            EnqueueToAll(pkt);
    }

    public bool TryStepUpPacketSize(out int newSizeMs)
    {
        if (IsLive)
        {
            newSizeMs = _config.LivePacketSizeMs;
            return false;
        }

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

    public bool TryResetPacketSize(out int newSizeMs)
    {
        if (IsLive)
        {
            newSizeMs = _config.LivePacketSizeMs;
            return false;
        }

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

    public Task StartAsync(CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            long idleSinceTick = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                if (AnyQueueFull())
                {
                    Thread.Sleep(IsLive ? 1 : 2);
                    continue;
                }

                int packetMs = ActivePacketSizeMs;

                // Pace live capture so PacketEngine doesn't flood queues with fake silence
                // faster than real time while still staying alive if capture goes quiet.
                if (IsLive)
                {
                    int neededSourceSamples =
                        (int)((long)SourceWaveFormat.SampleRate * SourceWaveFormat.Channels * packetMs / 1000L);

                    if (_audioSource.BufferedSamples < neededSourceSamples)
                    {
                        if (idleSinceTick == 0)
                            idleSinceTick = System.Diagnostics.Stopwatch.GetTimestamp();

                        double idleMs = (System.Diagnostics.Stopwatch.GetTimestamp() - idleSinceTick) * 1000.0
                                        / System.Diagnostics.Stopwatch.Frequency;
                        if (idleMs < Math.Max(20, packetMs * 2))
                        {
                            Thread.Sleep(1);
                            continue;
                        }
                    }
                    else
                    {
                        idleSinceTick = 0;
                    }
                }

                var packet = ReadNextPacket(packetMs);
                if (packet == null)
                {
                    Console.WriteLine("PacketEngine: reached end of audio source.");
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
        _audioSource.Stop();
        _audioSource.Dispose();
    }

    private sealed class AudioSourceSampleProvider : ISampleProvider
    {
        private readonly IAudioSource _inner;

        public AudioSourceSampleProvider(IAudioSource inner) => _inner = inner;

        public WaveFormat WaveFormat => _inner.WaveFormat;

        public int Read(float[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
    }
}
