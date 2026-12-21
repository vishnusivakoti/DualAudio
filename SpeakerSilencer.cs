using NAudio.CoreAudioApi;

namespace DualBluetoothPOC;

/// <summary>
/// Temporarily saves a speaker endpoint's volume % and mute state, sets volume to 0%
/// while live process loopback runs, and reliably restores the original values on
/// normal exit, Ctrl+C, or process termination.
/// </summary>
public sealed class SpeakerSilencer : IDisposable
{
    private readonly MMDeviceEnumerator _enumerator = new();
    private readonly MMDevice? _device;
    private readonly float _originalVolume;
    private readonly bool _originalMute;
    private readonly EventHandler _processExitHandler;
    private int _restored;

    public SpeakerSilencer(string deviceNameContains)
    {
        _processExitHandler = (_, _) => Restore();

        var active = _enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
        _device = active.FirstOrDefault(d =>
            d.FriendlyName.Contains(deviceNameContains, StringComparison.OrdinalIgnoreCase) &&
            !d.FriendlyName.Contains("Headphones", StringComparison.OrdinalIgnoreCase) &&
            !d.FriendlyName.Contains("Hands-Free", StringComparison.OrdinalIgnoreCase));

        if (_device == null) return;

        var vol = _device.AudioEndpointVolume;
        _originalVolume = vol.MasterVolumeLevelScalar;
        _originalMute = vol.Mute;

        AppDomain.CurrentDomain.ProcessExit += _processExitHandler;

        // Set volume to 0% while keeping Mute flag untouched (verified on Build 26320)
        vol.MasterVolumeLevelScalar = 0f;
        Console.WriteLine($"SpeakerSilencer: saved {_device.FriendlyName} volume at {_originalVolume:P0} (Mute={_originalMute}) -> set to 0%");
    }

    public void Restore()
    {
        if (Interlocked.Exchange(ref _restored, 1) != 0)
            return;

        try
        {
            if (_device != null)
            {
                _device.AudioEndpointVolume.MasterVolumeLevelScalar = _originalVolume;
                _device.AudioEndpointVolume.Mute = _originalMute;
                Console.WriteLine($"SpeakerSilencer: restored {_device.FriendlyName} to {_originalVolume:P0} (Mute={_originalMute})");
            }
        }
        catch
        {
            // Best-effort restore on shutdown
        }
    }

    public void Dispose()
    {
        AppDomain.CurrentDomain.ProcessExit -= _processExitHandler;
        Restore();
        _device?.Dispose();
        _enumerator.Dispose();
    }
}
