namespace WatchiM.Models;

/// <summary>
/// Represents an active WASAPI render audio endpoint.
/// </summary>
public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault)
{
    public override string ToString() => IsDefault
        ? Services.LocalizationService.Instance.Format("StrAudio_DeviceWithDefault", Name)
        : Name;
}
