using NAudio.CoreAudioApi;
using System.Diagnostics;

namespace DualBluetoothPOC;

/// <summary>
/// Measures what Windows actually reports for each active stereo render endpoint
/// during a short silent stream:
///   - DefaultDevicePeriod / CurrentPadding
///   - IAudioClient::GetStreamLatency() (often 0.00 ms in shared mode on Win11)
///   - BeyondPad = (Written - AudioClock.GetPosition()) - CurrentPadding
///     (captures Bluetooth AVDTP Delay Reporting exposed via IAudioClock,
///      and will verify our future DualBT Virtual Speaker driver!)
/// </summary>
public static class LatencyProbe
{
    public static void Run(int durationMs = 3000)
    {
        Console.WriteLine("=== DualBluetoothPOC — Active Endpoint Latency Probe ===");
        Console.WriteLine($"Running ~{durationMs / 1000.0:F1} s silent stream per active stereo render endpoint...");
        Console.WriteLine();

        using var enumerator = new MMDeviceEnumerator();
        var devices = enumerator
            .EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active)
            .Where(d =>
                !d.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) &&
                !d.FriendlyName.Contains("Headset", StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (devices.Count == 0)
        {
            Console.WriteLine("No active stereo render endpoints found.");
            return;
        }

        Console.WriteLine(
            $"{"Device",-34} | {"Period",7} | {"StrmLat",8} | {"AvgPad",7} | {"BeyondPad (avg)",16} | {"Range",15}");
        Console.WriteLine(new string('-', 102));

        foreach (var device in devices)
        {
            try
            {
                ProbeDevice(device, durationMs);
            }
            catch (Exception ex)
            {
                Console.WriteLine($"{Truncate(device.FriendlyName, 34),-34} | Error: {ex.Message}");
            }
        }

        Console.WriteLine();
        Console.WriteLine("Note: Devices supporting AVDTP Delay Reporting (or our future virtual driver)");
        Console.WriteLine("      expose downstream delay in 'BeyondPad' via IAudioClock::GetPosition().");
        Console.WriteLine("      A low Bluetooth value (~10-25 ms) means air/DSP lag is unreported.");
    }

    private static void ProbeDevice(MMDevice device, int durationMs)
    {
        var ac = device.AudioClient;
        var fmt = ac.MixFormat;
        double periodMs = ac.DefaultDevicePeriod / 10_000.0;

        ac.Initialize(
            AudioClientShareMode.Shared,
            AudioClientStreamFlags.None,
            bufferDuration: 1_000_000, // 100 ms
            periodicity: 0,
            waveFormat: fmt,
            audioSessionGuid: Guid.Empty);

        using var renderClient = ac.AudioRenderClient;
        int bufferFrames = ac.BufferSize;

        // Pre-fill full buffer with silence
        renderClient.GetBuffer(bufferFrames);
        renderClient.ReleaseBuffer(bufferFrames, AudioClientBufferFlags.Silent);
        ulong writtenFrames = (ulong)bufferFrames;

        using var clock = ac.AudioClockClient;
        double clockFreq = clock.Frequency;

        var padSamples = new List<double>();
        var beyondPadSamples = new List<double>();
        double lastStreamLatencyMs = 0;

        var sw = Stopwatch.StartNew();
        ac.Start();

        const int sampleStepMs = 600;
        int nextSampleAt = sampleStepMs;

        while (sw.ElapsedMilliseconds < durationMs)
        {
            int pad = ac.CurrentPadding;
            int avail = bufferFrames - pad;
            if (avail > 0)
            {
                renderClient.GetBuffer(avail);
                renderClient.ReleaseBuffer(avail, AudioClientBufferFlags.Silent);
                writtenFrames += (ulong)avail;
            }

            if (sw.ElapsedMilliseconds >= nextSampleAt)
            {
                clock.GetPosition(out ulong rawPos, out _);
                double posMs = rawPos * 1000.0 / clockFreq;
                double writtenMs = writtenFrames * 1000.0 / fmt.SampleRate;
                double padMs = ac.CurrentPadding * 1000.0 / fmt.SampleRate;
                double beyondPadMs = (writtenMs - posMs) - padMs;

                padSamples.Add(padMs);
                beyondPadSamples.Add(beyondPadMs);
                lastStreamLatencyMs = ac.StreamLatency / 10_000.0;
                nextSampleAt += sampleStepMs;
            }

            Thread.Sleep(10);
        }

        ac.Stop();

        if (beyondPadSamples.Count == 0)
        {
            Console.WriteLine($"{Truncate(device.FriendlyName, 34),-34} | No samples collected");
            return;
        }

        double avgPad = padSamples.Average();
        double avgBeyond = beyondPadSamples.Average();
        double minBeyond = beyondPadSamples.Min();
        double maxBeyond = beyondPadSamples.Max();

        Console.WriteLine(
            $"{Truncate(device.FriendlyName, 34),-34} | " +
            $"{periodMs,5:F2}ms | " +
            $"{lastStreamLatencyMs,6:F2}ms | " +
            $"{avgPad,5:F1}ms | " +
            $"{avgBeyond,14:F1}ms | " +
            $"{minBeyond,5:F1}-{maxBeyond,5:F1}ms");
    }

    private static string Truncate(string s, int maxLen) =>
        s.Length <= maxLen ? s : s[..(maxLen - 1)] + "…";
}
