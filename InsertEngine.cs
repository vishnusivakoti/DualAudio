using NAudio.CoreAudioApi;
using NAudio.Wave;
using System.Collections.Concurrent;
using System.Diagnostics;

namespace DualBluetoothPOC;

/// <summary>
/// Owns a single output device's packet queue, WASAPI session, per-device volume,
/// software probe ACK signal, and consumption/underflow telemetry.
/// </summary>
public sealed class InsertEngine : IDisposable
{
    private readonly ResolvedDevice _resolved;
    private readonly PacketQueueStream _stream;
    private readonly WasapiOut _output;
    private readonly ManualResetEventSlim _probeAck = new(false);
    private bool _disposed;

    public InsertEngine(ResolvedDevice resolved, AudioConfig config, int wasapiLatencyMs)
    {
        _resolved = resolved;
        _stream = new PacketQueueStream(
            config.TargetSampleRate,
            config.TargetChannels,
            resolved.Config.Volume,
            _probeAck);

        _output = new WasapiOut(
            resolved.Device,
            AudioClientShareMode.Shared,
            useEventSync: true,
            latency: wasapiLatencyMs);

        _output.PlaybackStopped += (_, e) =>
        {
            if (e.Exception != null)
                Console.WriteLine($"{Label} error: {e.Exception.Message}");
        };
    }

    public string Label => _resolved.Config.DisplayLabel;
    public double ManualDelayMs => _resolved.Config.ManualDelayMs;
    public long ProbeAckTimestamp => _stream.ProbeAckTimestamp;
    public long FirstMusicTimestamp => _stream.FirstMusicTimestamp;
    public long MusicFramesConsumed => _stream.MusicFramesConsumed;
    public long BufferedFrames => _stream.BufferedFrames;
    public long Underflows => _stream.Underflows;

    public void Init() => _output.Init(_stream.ToWaveProvider());

    public void Play() => _output.Play();

    public void Stop() => _output.Stop();

    public void Enqueue(AudioPacket packet) => _stream.Enqueue(packet);

    public bool WaitForProbeAck(int timeoutMs) => _probeAck.Wait(timeoutMs);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _output.Dispose();
        _probeAck.Dispose();
    }

    private sealed class PacketQueueStream : ISampleProvider
    {
        private readonly ConcurrentQueue<AudioPacket> _queue = new();
        private readonly ManualResetEventSlim _probeAck;
        private readonly int _channels;
        private readonly float _volume;

        private AudioPacket? _current;
        private int _currentOffset;
        private int _probeAckSent;
        private long _probeAckTimestamp;
        private int _firstMusicRecorded;
        private long _firstMusicTimestamp;
        private long _musicFramesConsumed;
        private long _queuedFrames;
        private long _underflows;
        private bool _musicStarted;

        public PacketQueueStream(
            int sampleRate,
            int channels,
            float volume,
            ManualResetEventSlim probeAck)
        {
            WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(sampleRate, channels);
            _channels = channels;
            _volume = volume;
            _probeAck = probeAck;
        }

        public WaveFormat WaveFormat { get; }
        public long ProbeAckTimestamp => Interlocked.Read(ref _probeAckTimestamp);
        public long FirstMusicTimestamp => Interlocked.Read(ref _firstMusicTimestamp);
        public long MusicFramesConsumed => Interlocked.Read(ref _musicFramesConsumed);
        public long BufferedFrames => Math.Max(0, Interlocked.Read(ref _queuedFrames));
        public long Underflows => Interlocked.Read(ref _underflows);

        public void Enqueue(AudioPacket packet)
        {
            Interlocked.Add(ref _queuedFrames, packet.FrameCount);
            _queue.Enqueue(packet);
        }

        public int Read(float[] buffer, int offset, int count)
        {
            int written = 0;

            while (written < count)
            {
                if (_current == null)
                {
                    if (!_queue.TryDequeue(out _current))
                    {
                        // Plain loop avoids ArrayTypeMismatchException from NAudio WaveBuffer aliasing byte[] as float[]
                        int dstClear = offset + written;
                        int toClear = count - written;
                        for (int i = 0; i < toClear; i++)
                            buffer[dstClear + i] = 0f;

                        if (_musicStarted)
                            Interlocked.Increment(ref _underflows);
                        return count;
                    }

                    _currentOffset = 0;

                    if (_current.IsProbe && Interlocked.Exchange(ref _probeAckSent, 1) == 0)
                    {
                        Interlocked.Exchange(ref _probeAckTimestamp, Stopwatch.GetTimestamp());
                        _probeAck.Set();
                    }

                    if (_current.IsFirstMusic && Interlocked.Exchange(ref _firstMusicRecorded, 1) == 0)
                    {
                        Interlocked.Exchange(ref _firstMusicTimestamp, Stopwatch.GetTimestamp());
                        _musicStarted = true;
                    }
                }

                int available = _current.SampleCount - _currentOffset;
                int toCopy = Math.Min(available, count - written);
                var src = _current.Samples;
                int srcIdx = _currentOffset;
                int dstIdx = offset + written;
                float vol = _volume;

                for (int i = 0; i < toCopy; i++)
                    buffer[dstIdx + i] = src[srcIdx + i] * vol;

                int framesCopied = toCopy / _channels;
                Interlocked.Add(ref _queuedFrames, -framesCopied);
                if (_current.Id > 0)
                    Interlocked.Add(ref _musicFramesConsumed, framesCopied);

                _currentOffset += toCopy;
                written += toCopy;

                if (_currentOffset >= _current.SampleCount)
                    _current = null;
            }

            return count;
        }
    }
}
