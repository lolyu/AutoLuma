using AutoLuma.Models;

namespace AutoLuma.Services.Display;

public interface IMonitorManager : IDisposable
{
    IReadOnlyList<MonitorInfo> Monitors { get; }

    event EventHandler? MonitorsChanged;
    event EventHandler? SystemResumed;

    Task RefreshMonitorsAsync(CancellationToken cancellationToken = default);

    Task SetBrightnessAsync(string monitorId, int brightness, bool smooth = false, int transitionMs = 500, CancellationToken cancellationToken = default);

    Task SetAllMonitorsBrightnessAsync(
        int baseBrightness,
        bool applyOffsetsAndExclusions,
        bool smooth = true,
        int transitionMs = 600,
        CancellationToken cancellationToken = default);
}
