using NAudio.Wave;

namespace DualBluetoothPOC;

/// <summary>
/// Thread-safe circular buffer for live captured float PCM samples.
/// Drops oldest samples on overflow to keep latency bounded, and zero-pads on empty reads
/// so PacketEngine stays alive during pauses in the captured app.
/// </summary>
public sealed class LiveFloatRingBuffer
{
    private readonly float[] _buffer;
    private readonly object _sync = new();
    private int _readPos;
    private int _writePos;
    private int _count;
    private long _droppedSamples;

    public LiveFloatRingBuffer(int capacitySamples)
    {
        _buffer = new float[capacitySamples];
    }

    public int BufferedSamples
    {
        get
        {
            lock (_sync)
                return _count;
        }
    }

    public long DroppedSamples => Interlocked.Read(ref _droppedSamples);

    public void Write(float[] samples, int count)
    {
        if (count <= 0) return;

        lock (_sync)
        {
            int cap = _buffer.Length;
            int start = 0;

            // If incoming chunk alone exceeds capacity, keep only the newest tail
            if (count > cap)
            {
                int skip = count - cap;
                start = skip;
                count = cap;
                Interlocked.Add(ref _droppedSamples, skip);
            }

            // Drop oldest samples if buffer doesn't have enough room
            int overflow = (_count + count) - cap;
            if (overflow > 0)
            {
                _readPos = (_readPos + overflow) % cap;
                _count -= overflow;
                Interlocked.Add(ref _droppedSamples, overflow);
            }

            int first = Math.Min(count, cap - _writePos);
            Array.Copy(samples, start, _buffer, _writePos, first);
            int remaining = count - first;
            if (remaining > 0)
                Array.Copy(samples, start + first, _buffer, 0, remaining);

            _writePos = (_writePos + count) % cap;
            _count += count;
        }
    }

    public int Read(float[] dest, int offset, int count)
    {
        int read;
        lock (_sync)
        {
            read = Math.Min(count, _count);
            if (read > 0)
            {
                int cap = _buffer.Length;
                int first = Math.Min(read, cap - _readPos);
                Array.Copy(_buffer, _readPos, dest, offset, first);
                int remaining = read - first;
                if (remaining > 0)
                    Array.Copy(_buffer, 0, dest, offset + first, remaining);

                _readPos = (_readPos + read) % cap;
                _count -= read;
            }
        }

        // Zero-pad any shortfall so live stream never stalls or terminates
        if (read < count)
            Array.Clear(dest, offset + read, count - read);

        return count;
    }

    public static int ConvertBytesToFloats(byte[] raw, int bytesRecorded, WaveFormat fmt, float[] dest)
    {
        int bytesPerSample = fmt.BitsPerSample / 8;
        int totalSamples = bytesRecorded / bytesPerSample;
        int count = Math.Min(totalSamples, dest.Length);

        bool isFloat = fmt.Encoding == WaveFormatEncoding.IeeeFloat ||
                       (fmt.Encoding == WaveFormatEncoding.Extensible && fmt.BitsPerSample == 32);

        if (isFloat && bytesPerSample == 4)
        {
            Buffer.BlockCopy(raw, 0, dest, 0, count * 4);
            return count;
        }

        if (bytesPerSample == 2)
        {
            for (int i = 0; i < count; i++)
                dest[i] = BitConverter.ToInt16(raw, i * 2) / 32768f;
            return count;
        }

        if (bytesPerSample == 3)
        {
            for (int i = 0; i < count; i++)
            {
                int b = i * 3;
                int val = raw[b] | (raw[b + 1] << 8) | ((sbyte)raw[b + 2] << 16);
                dest[i] = val / 8388608f;
            }
            return count;
        }

        if (bytesPerSample == 4)
        {
            for (int i = 0; i < count; i++)
                dest[i] = BitConverter.ToInt32(raw, i * 4) / 2147483648f;
            return count;
        }

        return 0;
    }
}
