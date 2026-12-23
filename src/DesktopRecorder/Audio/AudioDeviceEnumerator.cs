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
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = def?.ID;
            }
            catch
            {
                // No default render endpoint connected
            }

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
            string? defaultId = null;
            try
            {
                using var def = enumerator.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Communications);
                defaultId = def?.ID;
            }
            catch
            {
                // No default capture endpoint connected
            }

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
        var enumerator = new MMDeviceEnumerator();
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

            Role role = flow == DataFlow.Render ? Role.Multimedia : Role.Multimedia;
            return enumerator.GetDefaultAudioEndpoint(flow, role);
        }
        catch
        {
            return null;
        }
        finally
        {
            enumerator.Dispose();
        }
    }
}
