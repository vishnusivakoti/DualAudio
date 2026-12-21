using System.Text.Json;

namespace DualBluetoothPOC;

public sealed class DeviceConfig
{
    public string Name { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public float Volume { get; set; } = 0.25f;
    public double ManualDelayMs { get; set; } = 0.0;

    public string DisplayLabel => string.IsNullOrWhiteSpace(Label) ? Name : Label;
}

public sealed class AudioConfig
{
    // SourceMode: "File" | "Loopback" | "Process"
    public string SourceMode { get; set; } = "File";
    public string AudioFile { get; set; } = "test.mp3";
    public string LoopbackDeviceName { get; set; } = "Speaker";
    public string ProcessName { get; set; } = "system";

    public int TargetSampleRate { get; set; } = 48000;
    public int TargetChannels { get; set; } = 2;
    public List<DeviceConfig> Devices { get; set; } = [];

    public int WasapiLatencyMs { get; set; } = 100;
    public int WarmupMs { get; set; } = 1500;
    public int ProbePacketMs { get; set; } = 5;
    public int InitialPacketMs { get; set; } = 10;
    public int PredecodePackets { get; set; } = 10;
    public int[] PacketSizeLadderMs { get; set; } = [10, 50, 200, 500, 1000];
    public int MaxBufferMs { get; set; } = 2500;

    // Low-latency settings used automatically when SourceMode is "Loopback" or "Process"
    public int LivePacketSizeMs { get; set; } = 10;
    public int LiveMaxBufferMs { get; set; } = 30;
    public int LiveWasapiLatencyMs { get; set; } = 15;
    public bool AutoSilenceSpeaker { get; set; } = true;

    public double MaxAutoAlignMs { get; set; } = 50.0;
    public double SyncThresholdMs { get; set; } = 10.0;
    public double ResyncDropMs { get; set; } = 20.0;
    public int MonitorIntervalMs { get; set; } = 2000;
    public int AckTimeoutMs { get; set; } = 2000;
    public bool AutoRampEnabled { get; set; } = true;
    public int DynamicRampStepUpChecks { get; set; } = 1;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    public static AudioConfig Load(string fileName = "appsettings.json")
    {
        string? resolvedPath = File.Exists(fileName)
            ? fileName
            : Path.Combine(AppContext.BaseDirectory, fileName);

        if (!File.Exists(resolvedPath))
            throw new FileNotFoundException($"Config file '{fileName}' was not found.", resolvedPath);

        string json = File.ReadAllText(resolvedPath);
        var config = JsonSerializer.Deserialize<AudioConfig>(json, JsonOptions)
            ?? throw new InvalidOperationException($"Failed to parse '{resolvedPath}'.");

        config.Validate();
        return config;
    }

    public void ApplyCliOverrides(string[] args)
    {
        if (args.Length == 0) return;

        string mode = args[0].ToLowerInvariant();
        if (mode is "file" or "loopback" or "process")
        {
            SourceMode = mode;
            if (args.Length >= 2 && !string.IsNullOrWhiteSpace(args[1]))
            {
                if (mode == "file") AudioFile = args[1];
                else if (mode == "loopback") LoopbackDeviceName = args[1];
                else if (mode == "process") ProcessName = args[1];
            }
        }
        else
        {
            throw new ArgumentException(
                $"Unknown argument '{args[0]}'. Usage: dotnet run [-- file [path] | loopback [device] | process [name|system]]");
        }

        Validate();
    }

    public void Validate()
    {
        string mode = SourceMode.ToLowerInvariant();
        if (mode is not ("file" or "loopback" or "process"))
            throw new InvalidOperationException("SourceMode must be 'File', 'Loopback', or 'Process'.");
        if (mode == "file" && string.IsNullOrWhiteSpace(AudioFile))
            throw new InvalidOperationException("AudioFile must not be empty when SourceMode is 'File'.");
        if (TargetSampleRate <= 0)
            throw new InvalidOperationException("TargetSampleRate must be positive.");
        if (TargetChannels is < 1 or > 2)
            throw new InvalidOperationException("TargetChannels must be 1 or 2.");
        if (Devices.Count < 2)
            throw new InvalidOperationException("Configure at least 2 devices in appsettings.json.");
        if (Devices.Any(d => string.IsNullOrWhiteSpace(d.Name)))
            throw new InvalidOperationException("Each device entry must have a non-empty Name.");
        if (Devices.Any(d => d.Volume is < 0f or > 1f))
            throw new InvalidOperationException("Each device Volume must be between 0.0 and 1.0.");
        if (Devices.Any(d => d.ManualDelayMs is < 0.0 or > 500.0))
            throw new InvalidOperationException("Each device ManualDelayMs must be between 0 and 500.");
        if (ProbePacketMs <= 0)
            throw new InvalidOperationException("ProbePacketMs must be positive.");
        if (InitialPacketMs <= 0)
            throw new InvalidOperationException("InitialPacketMs must be positive.");
        if (PacketSizeLadderMs.Length == 0 || PacketSizeLadderMs.Any(ms => ms <= 0))
            throw new InvalidOperationException("PacketSizeLadderMs must contain positive values.");
        if (MaxBufferMs <= 0 || LivePacketSizeMs <= 0 || LiveMaxBufferMs <= 0 || LiveWasapiLatencyMs <= 0)
            throw new InvalidOperationException("Buffer and packet size values must be positive.");
        if (DynamicRampStepUpChecks <= 0)
            throw new InvalidOperationException("DynamicRampStepUpChecks must be at least 1.");
    }
}
