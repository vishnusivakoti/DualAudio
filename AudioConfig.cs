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
    public string AudioFile { get; set; } = "test.mp3";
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

    public void Validate()
    {
        if (string.IsNullOrWhiteSpace(AudioFile))
            throw new InvalidOperationException("AudioFile must not be empty.");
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
        if (MaxBufferMs <= 0)
            throw new InvalidOperationException("MaxBufferMs must be positive.");
        if (DynamicRampStepUpChecks <= 0)
            throw new InvalidOperationException("DynamicRampStepUpChecks must be at least 1.");
    }
}
