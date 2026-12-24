using DualBluetoothPOC;

if (args.Length > 0 && args[0].Equals("probe", StringComparison.OrdinalIgnoreCase))
{
    LatencyProbe.Run();
    return;
}

Console.WriteLine("=== DualBluetoothPOC — E4 Modular Packet Engine ===");

AudioConfig config;
try
{
    config = AudioConfig.Load("appsettings.json");
    config.ApplyCliOverrides(args);
}
catch (Exception ex)
{
    Console.WriteLine($"Config error: {ex.Message}");
    return;
}

using var deviceManager = new DeviceManager();
List<ResolvedDevice> devices;
try
{
    devices = deviceManager.ResolveDevices(config.Devices);
}
catch (Exception ex)
{
    Console.WriteLine($"Device error: {ex.Message}");
    return;
}

foreach (var d in devices)
    DeviceManager.PrintDeviceInfo(d);
Console.WriteLine();

var insertEngines = new List<InsertEngine>(devices.Count);
SpeakerSilencer? speakerSilencer = null;
try
{
    IAudioSource audioSource = config.SourceMode.ToLowerInvariant() switch
    {
        "file" => new FileAudioSource(config.AudioFile),
        "loopback" => new LoopbackAudioSource(config),
        "process" => new ProcessLoopbackAudioSource(config),
        _ => throw new InvalidOperationException($"Unsupported SourceMode '{config.SourceMode}'.")
    };

    if (audioSource.IsLive && config.AutoSilenceSpeaker && config.SourceMode.Equals("process", StringComparison.OrdinalIgnoreCase))
        speakerSilencer = new SpeakerSilencer(config.LoopbackDeviceName);

    int wasapiLatencyMs = audioSource.IsLive ? config.LiveWasapiLatencyMs : config.WasapiLatencyMs;
    foreach (var d in devices)
    {
        var engine = new InsertEngine(d, config, wasapiLatencyMs);
        engine.Init();
        insertEngines.Add(engine);
    }

    using var packetEngine = new PacketEngine(config, audioSource, insertEngines);
    Console.WriteLine($"Source: {packetEngine.SourceDescription}");
    Console.WriteLine($"Source format: {packetEngine.SourceWaveFormat}");
    Console.WriteLine($"WASAPI output latency setting: {wasapiLatencyMs} ms");
    if (packetEngine.WasResampled)
        Console.WriteLine($"Resampling ONCE: {packetEngine.SourceWaveFormat.SampleRate} Hz -> {config.TargetSampleRate} Hz");
    Console.WriteLine();

    packetEngine.PredecodeStartup();

    var coordinator = new SyncCoordinator(config, insertEngines, packetEngine);
    if (!coordinator.StartWarmupProbeAndAlign())
    {
        foreach (var e in insertEngines) e.Stop();
        return;
    }

    using var cts = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) =>
    {
        e.Cancel = true;
        cts.Cancel();
    };

    Task producerTask = packetEngine.StartAsync(cts.Token);
    Task monitorTask = coordinator.RunMonitorAsync(cts.Token);

    // Wait for either Enter or Ctrl+C without blocking SpeakerSilencer restore
    while (!cts.IsCancellationRequested)
    {
        if (!Console.IsInputRedirected && Console.KeyAvailable)
        {
            var key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
                break;
        }
        Thread.Sleep(50);
    }

    cts.Cancel();

    foreach (var e in insertEngines)
        e.Stop();

    try
    {
        Task.WaitAll([producerTask, monitorTask], 1000);
    }
    catch (AggregateException)
    {
        // Expected when cancellation unwinds background tasks
    }

    Console.WriteLine("Playback stopped.");
}
catch (Exception ex)
{
    Console.WriteLine($"Runtime error: {ex.Message}");
}
finally
{
    foreach (var e in insertEngines)
        e.Dispose();
    speakerSilencer?.Dispose();
}
