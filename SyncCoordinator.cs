using System.Diagnostics;

namespace DualBluetoothPOC;

/// <summary>
/// Coordinates synchronized warm-up, probe/ACK measurement, auto + manual
/// alignment silence injection, dynamic packet-size ramping, and live telemetry.
/// Works with 2 or more InsertEngine instances.
/// </summary>
public sealed class SyncCoordinator
{
    private readonly AudioConfig _config;
    private readonly IReadOnlyList<InsertEngine> _engines;
    private readonly PacketEngine _packetEngine;

    public SyncCoordinator(
        AudioConfig config,
        IReadOnlyList<InsertEngine> engines,
        PacketEngine packetEngine)
    {
        _config = config;
        _engines = engines;
        _packetEngine = packetEngine;
    }

    public bool StartWarmupProbeAndAlign()
    {
        int count = _engines.Count;
        int probeFrames = _config.TargetSampleRate * _config.ProbePacketMs / 1000;
        var probePacket = AudioPacket.CreateSilence(
            id: 0,
            frames: probeFrames,
            channels: _config.TargetChannels,
            isProbe: true);

        using var startReady = new CountdownEvent(count);
        using var startGo = new ManualResetEventSlim(false);
        using var probeReady = new CountdownEvent(count);
        using var probeGo = new ManualResetEventSlim(false);

        var tasks = new Task[count];
        for (int i = 0; i < count; i++)
        {
            var engine = _engines[i];
            tasks[i] = Task.Run(() =>
            {
                startReady.Signal();
                startGo.Wait();
                engine.Play();

                probeReady.Signal();
                probeGo.Wait();
                engine.Enqueue(probePacket);
            });
        }

        // Phase 1: Warm-up silence on all devices simultaneously
        startReady.Wait();
        Console.WriteLine($"Phase 1: Warming up {count} device(s) with {_config.WarmupMs} ms of silence...");
        startGo.Set();
        probeReady.Wait();
        Thread.Sleep(_config.WarmupMs);

        // Phase 2: Send tiny probe packet to all devices together and wait for ACKs
        Console.WriteLine($"Phase 2: Sending {_config.ProbePacketMs} ms probe packet ({probeFrames} frames)...");
        probeGo.Set();
        Task.WaitAll(tasks);

        foreach (var engine in _engines)
        {
            if (!engine.WaitForProbeAck(_config.AckTimeoutMs))
            {
                Console.WriteLine($"ERROR: Timed out waiting for software ACK from {engine.Label}.");
                return false;
            }
        }

        // Phase 3: Align every faster consumer to the slowest ACK timestamp (+ any ManualDelayMs)
        long slowestTick = _engines.Max(e => e.ProbeAckTimestamp);
        long earliestTick = _engines.Min(e => e.ProbeAckTimestamp);
        double probeSpreadMs = (slowestTick - earliestTick) * 1000.0 / Stopwatch.Frequency;
        var fastest = _engines.First(e => e.ProbeAckTimestamp == earliestTick);
        Console.WriteLine($"Probe ACK spread: {probeSpreadMs:F3} ms (fastest: {fastest.Label})");

        for (int i = 0; i < count; i++)
        {
            var engine = _engines[i];
            double autoDelayMs = (slowestTick - engine.ProbeAckTimestamp) * 1000.0 / Stopwatch.Frequency;
            autoDelayMs = Math.Min(autoDelayMs, _config.MaxAutoAlignMs);
            double totalDelayMs = autoDelayMs + engine.ManualDelayMs;
            int delayFrames = (int)Math.Round(totalDelayMs * _config.TargetSampleRate / 1000.0);

            if (delayFrames > 0)
            {
                var alignPacket = AudioPacket.CreateSilence(
                    id: -1,
                    frames: delayFrames,
                    channels: _config.TargetChannels,
                    isProbe: false);
                engine.Enqueue(alignPacket);
                Console.WriteLine($"Alignment [{engine.Label}]: +{totalDelayMs:F3} ms ({delayFrames} frames) " +
                                  $"[auto={autoDelayMs:F3} ms, manual={engine.ManualDelayMs:F1} ms]");
            }
            else
            {
                Console.WriteLine($"Alignment [{engine.Label}]: 0 frames");
            }
        }

        // Start live source (if applicable) and immediately flush startup packets after ACK
        _packetEngine.StartSourceAndFlushStartup();
        return true;
    }

    public Task RunMonitorAsync(CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            while (!cancellationToken.IsCancellationRequested &&
                   _engines.Any(e => e.FirstMusicTimestamp == 0))
            {
                await DelayQuietly(10, cancellationToken);
            }

            if (!cancellationToken.IsCancellationRequested)
            {
                long minFirst = _engines.Min(e => e.FirstMusicTimestamp);
                long maxFirst = _engines.Max(e => e.FirstMusicTimestamp);
                double spreadMs = (maxFirst - minFirst) * 1000.0 / Stopwatch.Frequency;
                var leader = _engines.First(e => e.FirstMusicTimestamp == minFirst);

                Console.WriteLine($"Post-alignment Packet #1 spread: {spreadMs:F3} ms ({leader.Label} first)");
                if (_packetEngine.IsLive)
                {
                    Console.WriteLine($"Live mode: fixed {_config.LivePacketSizeMs} ms packets " +
                                      $"(max buffer {_config.LiveMaxBufferMs} ms, auto-ramp disabled for low latency)");
                }
                else
                {
                    Console.WriteLine($"Packet ladder: {string.Join(" -> ", _config.PacketSizeLadderMs)} ms " +
                                      $"(AutoRamp={(_config.AutoRampEnabled ? "ON" : "OFF")})");
                }
                Console.WriteLine("Dual playback running. Press Enter to stop.");
                Console.WriteLine();
            }

            var sw = Stopwatch.StartNew();
            int syncedStreak = 0;

            while (!cancellationToken.IsCancellationRequested)
            {
                await DelayQuietly(_config.MonitorIntervalMs, cancellationToken);
                if (cancellationToken.IsCancellationRequested) break;

                long minFrames = _engines.Min(e => e.MusicFramesConsumed);
                long maxFrames = _engines.Max(e => e.MusicFramesConsumed);
                double spreadMs = (maxFrames - minFrames) * 1000.0 / _config.TargetSampleRate;
                int activeMs = _packetEngine.ActivePacketSizeMs;
                string rampNote = "";

                if (_config.AutoRampEnabled && !_packetEngine.IsLive)
                {
                    if (spreadMs <= _config.SyncThresholdMs)
                    {
                        syncedStreak++;
                        if (syncedStreak >= _config.DynamicRampStepUpChecks)
                        {
                            syncedStreak = 0;
                            if (_packetEngine.TryStepUpPacketSize(out int nextMs))
                                rampNote = $"  [RAMP -> {nextMs} ms]";
                        }
                    }
                    else if (spreadMs >= _config.ResyncDropMs)
                    {
                        syncedStreak = 0;
                        if (_packetEngine.TryResetPacketSize(out int resetMs))
                            rampNote = $"  [DRIFT! DROP -> {resetMs} ms]";
                    }
                    else
                    {
                        syncedStreak = 0;
                    }
                }

                // Signed diff for 2 devices (A - B), or unsigned spread for 3+
                string diffText = _engines.Count == 2
                    ? $"{(_engines[0].MusicFramesConsumed - _engines[1].MusicFramesConsumed) * 1000.0 / _config.TargetSampleRate:+0.00;-0.00;0.00} ms"
                    : $"{spreadMs:F2} ms";

                string buffers = string.Join(", ", _engines.Select(e =>
                    $"{e.Label}={e.BufferedFrames * 1000.0 / _config.TargetSampleRate:F0}"));
                string underflows = string.Join(", ", _engines.Select(e =>
                    $"{e.Label}={e.Underflows}"));

                Console.WriteLine(
                    $"[t={sw.Elapsed.TotalSeconds,5:F1}s] Pkt={activeMs,4}ms | Sent={_packetEngine.PacketsSent,4} | " +
                    $"Diff={diffText} | Buf(ms): {buffers} | UF: {underflows}{rampNote}");
            }
        }, cancellationToken);
    }

    private static async Task DelayQuietly(int ms, CancellationToken token)
    {
        try
        {
            await Task.Delay(ms, token);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown
        }
    }
}
