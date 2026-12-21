using NAudio.CoreAudioApi;

namespace DualBluetoothPOC;

public sealed record ResolvedDevice(DeviceConfig Config, MMDevice Device);

public sealed class DeviceManager : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();

    public List<ResolvedDevice> ResolveDevices(IReadOnlyList<DeviceConfig> configs)
    {
        var activeEndpoints = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        var resolved = new List<ResolvedDevice>(configs.Count);

        foreach (var cfg in configs)
        {
            // Always prefer stereo A2DP Headphones endpoints (exclude Hands-Free / Headset HFP)
            var match = activeEndpoints.FirstOrDefault(d =>
                d.FriendlyName.Contains(cfg.Name, StringComparison.OrdinalIgnoreCase) &&
                !d.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase) &&
                !d.FriendlyName.Contains("Headset", StringComparison.OrdinalIgnoreCase));

            if (match == null)
            {
                throw new InvalidOperationException(
                    $"Active stereo endpoint not found for '{cfg.Name}'. Make sure it is connected.");
            }

            resolved.Add(new ResolvedDevice(cfg, match));
        }

        return resolved;
    }

    public static void PrintDeviceInfo(ResolvedDevice resolved)
    {
        var ac = resolved.Device.AudioClient;
        var fmt = ac.MixFormat;
        Console.WriteLine($"{resolved.Config.DisplayLabel}: {resolved.Device.FriendlyName}");
        Console.WriteLine($"  MixFormat: {fmt.SampleRate} Hz, {fmt.BitsPerSample}-bit, {fmt.Channels} ch ({fmt.Encoding})");
        Console.WriteLine($"  DefaultDevicePeriod: {ac.DefaultDevicePeriod / 10_000.0:F2} ms | " +
                          $"MinimumDevicePeriod: {ac.MinimumDevicePeriod / 10_000.0:F2} ms");
        Console.WriteLine($"  Config: Volume={resolved.Config.Volume:P0} | ManualDelayMs={resolved.Config.ManualDelayMs:F1} ms");
    }

    public void Dispose() => _enumerator.Dispose();
}
