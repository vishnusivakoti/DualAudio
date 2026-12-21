using DualBluetoothPOC;

Console.WriteLine("=== DualBluetoothPOC — Modular Packet Engine ===");

AudioConfig config;
try
{
    config = AudioConfig.Load("appsettings.json");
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
try
{
    foreach (var d in devices)
    {
        var engine = new InsertEngine(d, config);
        engine.Init();
        insertEngines.Add(engine);
    }

    using var packetEngine = new PacketEngine(config, insertEngines);
    Console.WriteLine($"Source file: {config.AudioFile} ({packetEngine.SourceWaveFormat})");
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
    Task producerTask = packetEngine.StartAsync(cts.Token);
    Task monitorTask = coordinator.RunMonitorAsync(cts.Token);

    Console.ReadLine();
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
}
