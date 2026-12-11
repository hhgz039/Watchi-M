using NAudio.CoreAudioApi;
using WatchiM.Models;

namespace WatchiM.Audio;

/// <summary>
/// Enumerates and resolves active WASAPI audio output endpoints.
/// </summary>
public static class WasapiDeviceEnumerator
{
    public static IReadOnlyList<AudioDeviceInfo> GetOutputDevices()
    {
        var result = new List<AudioDeviceInfo>();
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            string? defaultId = null;
            try
            {
                using var defaultDevice = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultId = defaultDevice.ID;
            }
            catch
            {
                // No default audio render device available.
            }

            var devices = enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active);
            foreach (var device in devices)
            {
                try
                {
                    result.Add(new AudioDeviceInfo(
                        device.ID,
                        device.FriendlyName,
                        string.Equals(device.ID, defaultId, StringComparison.OrdinalIgnoreCase)));
                }
                catch
                {
                    // Skip broken or transiently disconnected audio endpoints.
                }
                finally
                {
                    try { device.Dispose(); } catch { }
                }
            }
        }
        catch
        {
            // Return partially collected devices if COM enumeration fails.
        }

        return result;
    }

    public static MMDevice? ResolveDevice(string? deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                try
                {
                    var specific = enumerator.GetDevice(deviceId);
                    if (specific.State == DeviceState.Active && specific.DataFlow == DataFlow.Render)
                    {
                        return specific;
                    }
                    specific.Dispose();
                }
                catch
                {
                    // Device was disconnected or ID is stale; fall back to system default.
                }
            }

            try
            {
                return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
            }
            catch
            {
                return null;
            }
        }
        catch
        {
            return null;
        }
    }
}
