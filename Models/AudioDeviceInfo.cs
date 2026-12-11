namespace WatchiM.Models;

/// <summary>
/// Represents an active WASAPI render audio endpoint.
/// </summary>
public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault)
{
    public override string ToString() => IsDefault ? $"{Name} (系统默认)" : Name;
}
