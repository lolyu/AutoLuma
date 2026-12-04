using static AutoLuma.Services.Display.DisplayNativeMethods;

namespace AutoLuma.Services.Display;

internal sealed class DdcPhysicalHandle : IDisposable
{
    public IntPtr Handle { get; }
    public string Description { get; }
    public uint MinLevel { get; }
    public uint MaxLevel { get; }
    public int InitialBrightnessPercent { get; }
    public bool UseLowLevelVcp { get; }
    public SemaphoreSlim Gate { get; } = new(1, 1);

    private int _disposed;

    public DdcPhysicalHandle(
        IntPtr handle,
        string description,
        uint minLevel,
        uint maxLevel,
        int initialBrightnessPercent,
        bool useLowLevelVcp)
    {
        Handle = handle;
        Description = description;
        MinLevel = minLevel;
        MaxLevel = maxLevel;
        InitialBrightnessPercent = initialBrightnessPercent;
        UseLowLevelVcp = useLowLevelVcp;
    }

    public bool TrySetBrightnessPercent(int percent)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        int clamped = Math.Clamp(percent, 0, 100);
        uint rawValue = MaxLevel > MinLevel
            ? MinLevel + (uint)Math.Round((MaxLevel - MinLevel) * (clamped / 100.0))
            : (uint)clamped;

        const int maxAttempts = 3;
        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            bool ok = UseLowLevelVcp
                ? SetVCPFeature(Handle, VCP_CODE_LUMINANCE, rawValue)
                : SetMonitorBrightness(Handle, rawValue);

            if (ok)
            {
                return true;
            }

            // Fallback to VCP 0x10 if high-level call failed mid-session.
            if (!UseLowLevelVcp && SetVCPFeature(Handle, VCP_CODE_LUMINANCE, rawValue))
            {
                return true;
            }

            if (attempt < maxAttempts - 1)
            {
                Thread.Sleep(45);
            }
        }

        return false;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            try
            {
                DestroyPhysicalMonitor(Handle);
            }
            catch
            {
            }

            Gate.Dispose();
        }
    }
}

internal static class DdcCiBrightnessProvider
{
    public static List<DdcPhysicalHandle> ProbeHandlesForMonitor(IntPtr hMonitor)
    {
        var results = new List<DdcPhysicalHandle>();

        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMonitor, out uint count) || count == 0)
        {
            return results;
        }

        var physicalMonitors = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMonitor, count, physicalMonitors))
        {
            return results;
        }

        for (int i = 0; i < count; i++)
        {
            var pm = physicalMonitors[i];

            // Note: dxva2 physical monitor handles are 0-based indices, so IntPtr.Zero (0) is a valid handle.
            if (TryReadBrightness(pm.hPhysicalMonitor, out uint min, out uint cur, out uint max, out bool useVcp))
            {
                int percent = max > min
                    ? (int)Math.Round((cur - min) * 100.0 / (max - min))
                    : (int)Math.Clamp(cur, 0, 100);

                results.Add(new DdcPhysicalHandle(
                    pm.hPhysicalMonitor,
                    pm.szPhysicalMonitorDescription?.Trim() ?? string.Empty,
                    min,
                    max,
                    Math.Clamp(percent, 0, 100),
                    useVcp));
            }
            else
            {
                DestroyPhysicalMonitor(pm.hPhysicalMonitor);
            }
        }

        return results;
    }

    private static bool TryReadBrightness(IntPtr hPhysical, out uint min, out uint cur, out uint max, out bool useVcp)
    {
        min = 0;
        cur = 0;
        max = 100;
        useVcp = false;

        for (int attempt = 0; attempt < 2; attempt++)
        {
            if (GetMonitorBrightness(hPhysical, out min, out cur, out max) && max > min)
            {
                useVcp = false;
                return true;
            }

            if (GetVCPFeatureAndVCPFeatureReply(hPhysical, VCP_CODE_LUMINANCE, out _, out cur, out max) && max > 0)
            {
                min = 0;
                useVcp = true;
                return true;
            }

            if (attempt == 0)
            {
                Thread.Sleep(40);
            }
        }

        return false;
    }
}
