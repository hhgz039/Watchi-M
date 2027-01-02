namespace WatchiM.Models;

/// <summary>
/// Runtime CPU/GPU scheduling strategy for Watchi M visuals and background workers.
/// </summary>
public enum PerformanceMode
{
    /// <summary>Lock foreground animations &amp; 3D rendering to monitor refresh rate when headroom allows.</summary>
    PerformanceFirst = 0,
    /// <summary>Use full display refresh rate when idle and smoothly throttle under system load.</summary>
    Auto = 1,
    /// <summary>Cap foreground frame rate, reduce overdraw/shader intensity, and minimize background activity.</summary>
    PowerSaver = 2
}
