using DesktopRecorder.Models;
using NAudio.CoreAudioApi;

namespace DesktopRecorder.Audio;

public static class AudioDeviceEnumerator
{
    public static IReadOnlyList<AudioDeviceItem> GetSystemOutputDevices()
    {
        var list = new List<AudioDeviceItem>
        {
            new(null, "Default System Output (Speakers / Headphones)", IsDefault: true)
        };

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            using MMDevice? def = TryGetPreferredDefaultEndpoint(enumerator, DataFlow.Render);
            string? defaultId = def?.ID;

            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                using (device)
                {
                    bool isDef = defaultId is not null && string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase);
                    string label = isDef ? $"{device.FriendlyName} [Current Default]" : device.FriendlyName;
                    list.Add(new AudioDeviceItem(device.ID, label, IsDefault: false));
                }
            }
        }
        catch
        {
            // Audio service unavailable
        }

        return list;
    }

    public static IReadOnlyList<AudioDeviceItem> GetMicrophoneInputDevices()
    {
        var list = new List<AudioDeviceItem>
        {
            new(null, "Default Microphone", IsDefault: true)
        };

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            // Use the exact same Multimedia-first resolution order used when opening the device
            using MMDevice? def = TryGetPreferredDefaultEndpoint(enumerator, DataFlow.Capture);
            string? defaultId = def?.ID;

            foreach (MMDevice device in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                using (device)
                {
                    bool isDef = defaultId is not null && string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase);
                    string label = isDef ? $"{device.FriendlyName} [Current Default]" : device.FriendlyName;
                    list.Add(new AudioDeviceItem(device.ID, label, IsDefault: false));
                }
            }
        }
        catch
        {
            // Audio service unavailable
        }

        return list;
    }

    public static MMDevice? ResolveDevice(DataFlow flow, string? deviceId)
    {
        using var enumerator = new MMDeviceEnumerator();
        try
        {
            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try
                {
                    MMDevice specific = enumerator.GetDevice(deviceId);
                    if (specific.State == DeviceState.Active)
                    {
                        return specific;
                    }
                    specific.Dispose();
                }
                catch
                {
                    // Fall back to default endpoint if saved device was unplugged
                }
            }

            return TryGetPreferredDefaultEndpoint(enumerator, flow);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Consistently selects Role.Multimedia first (matching Windows' primary "Default Device" setting),
    /// falling back to Role.Console and Role.Communications only if no Multimedia default exists.
    /// </summary>
    private static MMDevice? TryGetPreferredDefaultEndpoint(MMDeviceEnumerator enumerator, DataFlow flow)
    {
        foreach (Role role in new[] { Role.Multimedia, Role.Console, Role.Communications })
        {
            try
            {
                if (enumerator.TryGetDefaultAudioEndpoint(flow, role, out MMDevice? endpoint) && endpoint is not null)
                {
                    return endpoint;
                }
            }
            catch
            {
                // Continue trying fallback role
            }
        }
        return null;
    }
}
