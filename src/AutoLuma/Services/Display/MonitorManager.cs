using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using AutoLuma.Models;
using static AutoLuma.Services.Display.DisplayNativeMethods;

namespace AutoLuma.Services.Display;

public sealed class MonitorManager : IMonitorManager
{
    private sealed class MonitorBinding : IDisposable
    {
        public required MonitorInfo Info { get; init; }
        public string? WmiInstanceName { get; init; }
        public DdcPhysicalHandle? DdcHandle { get; init; }
        public CancellationTokenSource? ActiveTransitionCts { get; set; }
        public object TransitionLock { get; } = new();
        public int PendingWriteValue = -1;
        public int WriterActive;

        public void Dispose()
        {
            lock (TransitionLock)
            {
                ActiveTransitionCts?.Cancel();
                ActiveTransitionCts?.Dispose();
                ActiveTransitionCts = null;
            }

            DdcHandle?.Dispose();
        }
    }

    private readonly WmiBrightnessProvider _wmiProvider = new();
    private readonly SemaphoreSlim _refreshGate = new(1, 1);
    private readonly object _bindingsLock = new();
    private readonly AppSettings _settings;
    private readonly DisplayChangeListener? _changeListener;

    private List<MonitorBinding> _bindings = new();
    private bool _disposed;

    public event EventHandler? MonitorsChanged;
    public event EventHandler? SystemResumed;

    public IReadOnlyList<MonitorInfo> Monitors
    {
        get
        {
            lock (_bindingsLock)
            {
                return _bindings.Select(b => b.Info).ToList();
            }
        }
    }

    public MonitorManager(AppSettings settings, bool enableHotPlugListener = true)
    {
        _settings = settings;

        if (enableHotPlugListener)
        {
            try
            {
                _changeListener = new DisplayChangeListener();
                _changeListener.DisplayEnvironmentChanged += async (_, _) =>
                {
                    if (!_disposed)
                    {
                        await RefreshMonitorsAsync().ConfigureAwait(false);
                    }
                };
                _changeListener.SystemResumed += (_, _) =>
                {
                    if (!_disposed)
                    {
                        SystemResumed?.Invoke(this, EventArgs.Empty);
                    }
                };
            }
            catch
            {
                // Ignore if created without a WPF dispatcher message loop (e.g. headless test).
            }
        }
    }

    public async Task RefreshMonitorsAsync(CancellationToken cancellationToken = default)
    {
        if (_disposed)
        {
            return;
        }

        await _refreshGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var newBindings = await Task.Run(DiscoverMonitors, cancellationToken).ConfigureAwait(false);

            List<MonitorBinding> oldBindings;
            lock (_bindingsLock)
            {
                oldBindings = _bindings;
                _bindings = newBindings;
            }

            foreach (var old in oldBindings)
            {
                old.Dispose();
            }

            MonitorsChanged?.Invoke(this, EventArgs.Empty);
        }
        finally
        {
            _refreshGate.Release();
        }
    }

    public Task SetBrightnessAsync(
        string monitorId,
        int brightness,
        bool smooth = false,
        int transitionMs = 500,
        CancellationToken cancellationToken = default)
    {
        MonitorBinding? binding;
        lock (_bindingsLock)
        {
            binding = _bindings.FirstOrDefault(b => string.Equals(b.Info.Id, monitorId, StringComparison.OrdinalIgnoreCase));
        }

        if (binding is null || !binding.Info.IsControllable)
        {
            return Task.CompletedTask;
        }

        int target = Math.Clamp(brightness, 0, 100);
        if (!smooth || Math.Abs(binding.Info.CurrentBrightness - target) <= 2)
        {
            CancelActiveTransition(binding);
            binding.Info.CurrentBrightness = target;
            EnqueueHardwareWrite(binding, target);
            return Task.CompletedTask;
        }

        return RunSmoothTransitionAsync(binding, target, transitionMs, cancellationToken);
    }

    public Task SetAllMonitorsBrightnessAsync(
        int baseBrightness,
        bool applyOffsetsAndExclusions,
        bool smooth = true,
        int transitionMs = 600,
        CancellationToken cancellationToken = default)
    {
        List<MonitorBinding> snapshot;
        lock (_bindingsLock)
        {
            snapshot = _bindings.ToList();
        }

        var tasks = new List<Task>();
        foreach (var binding in snapshot)
        {
            if (!binding.Info.IsControllable)
            {
                continue;
            }

            if (applyOffsetsAndExclusions && binding.Info.IsExcludedFromAuto)
            {
                continue;
            }

            int target = applyOffsetsAndExclusions
                ? Math.Clamp(baseBrightness + binding.Info.Offset, 0, 100)
                : Math.Clamp(baseBrightness, 0, 100);

            tasks.Add(SetBrightnessAsync(binding.Info.Id, target, smooth, transitionMs, cancellationToken));
        }

        return Task.WhenAll(tasks);
    }

    private void CancelActiveTransition(MonitorBinding binding)
    {
        lock (binding.TransitionLock)
        {
            binding.ActiveTransitionCts?.Cancel();
            binding.ActiveTransitionCts?.Dispose();
            binding.ActiveTransitionCts = null;
        }
    }

    private async Task RunSmoothTransitionAsync(
        MonitorBinding binding,
        int target,
        int transitionMs,
        CancellationToken externalToken)
    {
        CancellationTokenSource linkedCts;
        lock (binding.TransitionLock)
        {
            binding.ActiveTransitionCts?.Cancel();
            binding.ActiveTransitionCts?.Dispose();
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(externalToken);
            binding.ActiveTransitionCts = linkedCts;
        }

        int start = binding.Info.CurrentBrightness;
        int delta = target - start;
        if (delta == 0)
        {
            return;
        }

        // DDC/CI hardware buses typically tolerate ~12-18 writes/sec; WMI handles faster updates smoothly.
        int minStepDelayMs = binding.Info.ControlMethod == DisplayControlMethod.DdcCi ? 75 : 30;
        int clampedDuration = Math.Clamp(transitionMs, 100, 3000);
        int steps = Math.Clamp(clampedDuration / minStepDelayMs, 2, Math.Min(20, Math.Abs(delta)));
        int stepDelay = Math.Max(minStepDelayMs, clampedDuration / steps);

        try
        {
            for (int step = 1; step <= steps; step++)
            {
                linkedCts.Token.ThrowIfCancellationRequested();

                double progress = (double)step / steps;
                // Smooth ease-out curve.
                double eased = 1.0 - Math.Pow(1.0 - progress, 2);
                int intermediate = step == steps ? target : (int)Math.Round(start + delta * eased);

                binding.Info.CurrentBrightness = intermediate;
                EnqueueHardwareWrite(binding, intermediate);

                if (step < steps)
                {
                    await Task.Delay(stepDelay, linkedCts.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void EnqueueHardwareWrite(MonitorBinding binding, int brightness)
    {
        Volatile.Write(ref binding.PendingWriteValue, brightness);
        StartWriterIfNeeded(binding);
    }

    private void StartWriterIfNeeded(MonitorBinding binding)
    {
        if (Interlocked.CompareExchange(ref binding.WriterActive, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                while (!_disposed)
                {
                    int next = Interlocked.Exchange(ref binding.PendingWriteValue, -1);
                    if (next < 0)
                    {
                        break;
                    }

                    bool ok = await ApplyHardwareWriteAsync(binding, next).ConfigureAwait(false);
                    if (!ok)
                    {
                        binding.Info.StatusNote = "Hardware did not acknowledge brightness update";
                    }
                    else if (!string.IsNullOrEmpty(binding.Info.StatusNote))
                    {
                        binding.Info.StatusNote = string.Empty;
                    }

                    // Pace DDC/CI I2C writes slightly so external monitor controllers stay responsive.
                    if (binding.Info.ControlMethod == DisplayControlMethod.DdcCi)
                    {
                        await Task.Delay(40).ConfigureAwait(false);
                    }
                }
            }
            finally
            {
                Interlocked.Exchange(ref binding.WriterActive, 0);

                // Re-check in case a newer write arrived right before releasing WriterActive.
                if (!_disposed && Volatile.Read(ref binding.PendingWriteValue) >= 0)
                {
                    StartWriterIfNeeded(binding);
                }
            }
        });
    }

    private async Task<bool> ApplyHardwareWriteAsync(MonitorBinding binding, int value)
    {
        if (binding.Info.ControlMethod == DisplayControlMethod.Wmi && binding.WmiInstanceName is not null)
        {
            return _wmiProvider.TrySetBrightness(binding.WmiInstanceName, value);
        }

        if (binding.Info.ControlMethod == DisplayControlMethod.DdcCi && binding.DdcHandle is not null)
        {
            await binding.DdcHandle.Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return binding.DdcHandle.TrySetBrightnessPercent(value);
            }
            finally
            {
                binding.DdcHandle.Gate.Release();
            }
        }

        return false;
    }

    private List<MonitorBinding> DiscoverMonitors()
    {
        var bindings = new List<MonitorBinding>();
        var targetsByGdi = DisplayConfigHelper.QueryActiveTargetsByGdiName();
        var wmiDisplays = _wmiProvider.EnumerateDisplays();
        var matchedWmiInstances = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var hMonitors = new List<(IntPtr Handle, MONITORINFOEX Info)>();
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (IntPtr hMon, IntPtr _, ref RECT _, IntPtr _) =>
        {
            var mi = new MONITORINFOEX { cbSize = (uint)Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref mi))
            {
                hMonitors.Add((hMon, mi));
            }

            return true;
        }, IntPtr.Zero);

        // Order primary monitor first, then by GDI name.
        hMonitors.Sort((a, b) =>
        {
            bool aPrim = (a.Info.dwFlags & MONITORINFOF_PRIMARY) != 0;
            bool bPrim = (b.Info.dwFlags & MONITORINFOF_PRIMARY) != 0;
            if (aPrim != bPrim)
            {
                return aPrim ? -1 : 1;
            }

            return string.Compare(a.Info.szDevice, b.Info.szDevice, StringComparison.OrdinalIgnoreCase);
        });

        int displayIndex = 1;
        foreach (var (hMonitor, monInfo) in hMonitors)
        {
            string gdiName = monInfo.szDevice?.Trim() ?? $"DISPLAY{displayIndex}";
            bool isPrimary = (monInfo.dwFlags & MONITORINFOF_PRIMARY) != 0;

            targetsByGdi.TryGetValue(gdiName, out var targetMetas);
            var primaryMeta = targetMetas?.FirstOrDefault();

            // 1. Try matching an internal WMI display first.
            WmiDisplayEntry? wmiMatch = null;
            if (primaryMeta is not null && !string.IsNullOrEmpty(primaryMeta.NormalizedHardwareId))
            {
                wmiMatch = wmiDisplays.FirstOrDefault(w =>
                    !matchedWmiInstances.Contains(w.InstanceName) &&
                    string.Equals(w.NormalizedHardwareId, primaryMeta.NormalizedHardwareId, StringComparison.OrdinalIgnoreCase));
            }

            if (wmiMatch is null && primaryMeta?.IsInternal == true)
            {
                wmiMatch = wmiDisplays.FirstOrDefault(w => !matchedWmiInstances.Contains(w.InstanceName));
            }

            if (wmiMatch is not null)
            {
                matchedWmiInstances.Add(wmiMatch.InstanceName);

                string stableId = !string.IsNullOrEmpty(wmiMatch.NormalizedHardwareId)
                    ? $"WMI:{wmiMatch.NormalizedHardwareId}"
                    : $"WMI:{gdiName}";

                string name = FirstNonEmpty(
                    primaryMeta?.FriendlyName,
                    wmiMatch.FriendlyName,
                    "Built-in Display");

                var info = CreateMonitorInfo(
                    id: stableId,
                    friendlyName: name,
                    gdiDeviceName: gdiName,
                    devicePath: wmiMatch.InstanceName,
                    displayIndex: displayIndex++,
                    isPrimary: isPrimary,
                    isInternal: true,
                    method: DisplayControlMethod.Wmi,
                    currentBrightness: wmiMatch.CurrentBrightness,
                    minLevel: 0,
                    maxLevel: 100);

                bindings.Add(new MonitorBinding
                {
                    Info = info,
                    WmiInstanceName = wmiMatch.InstanceName
                });

                continue;
            }

            // 2. External display (or non-WMI): probe DDC/CI physical handles.
            var ddcHandles = DdcCiBrightnessProvider.ProbeHandlesForMonitor(hMonitor);
            if (ddcHandles.Count > 0)
            {
                for (int i = 0; i < ddcHandles.Count; i++)
                {
                    var handle = ddcHandles[i];
                    var meta = targetMetas is not null && i < targetMetas.Count ? targetMetas[i] : primaryMeta;

                    string hwId = meta?.NormalizedHardwareId ?? string.Empty;
                    string stableId = !string.IsNullOrEmpty(hwId)
                        ? $"DDC:{hwId}"
                        : $"DDC:{gdiName}:{i}";

                    string name = FirstNonEmpty(
                        meta?.FriendlyName,
                        CleanGenericMonitorDescription(handle.Description),
                        $"Display {displayIndex}");

                    var info = CreateMonitorInfo(
                        id: stableId,
                        friendlyName: name,
                        gdiDeviceName: gdiName,
                        devicePath: meta?.DevicePath ?? gdiName,
                        displayIndex: displayIndex++,
                        isPrimary: isPrimary && i == 0,
                        isInternal: meta?.IsInternal ?? false,
                        method: DisplayControlMethod.DdcCi,
                        currentBrightness: handle.InitialBrightnessPercent,
                        minLevel: (int)handle.MinLevel,
                        maxLevel: (int)handle.MaxLevel);

                    bindings.Add(new MonitorBinding
                    {
                        Info = info,
                        DdcHandle = handle
                    });
                }

                continue;
            }

            // 3. Connected monitor without WMI or DDC/CI support (e.g. DDC/CI disabled in OSD or virtual display).
            string fallbackHwId = primaryMeta?.NormalizedHardwareId ?? gdiName;
            string fallbackName = FirstNonEmpty(
                primaryMeta?.FriendlyName,
                primaryMeta?.IsInternal == true ? "Built-in Display" : null,
                $"Display {displayIndex}");

            var unsupportedInfo = CreateMonitorInfo(
                id: $"UNSUPPORTED:{fallbackHwId}",
                friendlyName: fallbackName,
                gdiDeviceName: gdiName,
                devicePath: primaryMeta?.DevicePath ?? gdiName,
                displayIndex: displayIndex++,
                isPrimary: isPrimary,
                isInternal: primaryMeta?.IsInternal ?? false,
                method: DisplayControlMethod.Unsupported,
                currentBrightness: 100,
                minLevel: 0,
                maxLevel: 100);
            unsupportedInfo.StatusNote = "DDC/CI not available (enable DDC/CI in monitor OSD)";

            bindings.Add(new MonitorBinding { Info = unsupportedInfo });
        }

        // Catch any unmatched WMI display (e.g., if QueryDisplayConfig failed to match hardware path).
        foreach (var remainingWmi in wmiDisplays.Where(w => !matchedWmiInstances.Contains(w.InstanceName)))
        {
            string stableId = $"WMI:{remainingWmi.NormalizedHardwareId}";
            var info = CreateMonitorInfo(
                id: stableId,
                friendlyName: FirstNonEmpty(remainingWmi.FriendlyName, "Built-in Display"),
                gdiDeviceName: @"\\.\DISPLAY" + displayIndex,
                devicePath: remainingWmi.InstanceName,
                displayIndex: displayIndex++,
                isPrimary: bindings.Count == 0,
                isInternal: true,
                method: DisplayControlMethod.Wmi,
                currentBrightness: remainingWmi.CurrentBrightness,
                minLevel: 0,
                maxLevel: 100);

            bindings.Add(new MonitorBinding
            {
                Info = info,
                WmiInstanceName = remainingWmi.InstanceName
            });
        }

        return bindings;
    }

    private MonitorInfo CreateMonitorInfo(
        string id,
        string friendlyName,
        string gdiDeviceName,
        string devicePath,
        int displayIndex,
        bool isPrimary,
        bool isInternal,
        DisplayControlMethod method,
        int currentBrightness,
        int minLevel,
        int maxLevel)
    {
        var pref = _settings.GetOrCreateMonitorPreference(id);
        return new MonitorInfo
        {
            Id = id,
            FriendlyName = friendlyName,
            GdiDeviceName = gdiDeviceName,
            DevicePath = devicePath,
            DisplayIndex = displayIndex,
            IsPrimary = isPrimary,
            IsInternal = isInternal,
            ControlMethod = method,
            CurrentBrightness = currentBrightness,
            MinHardwareLevel = minLevel,
            MaxHardwareLevel = maxLevel,
            Offset = pref.Offset,
            IsExcludedFromAuto = pref.ExcludedFromAuto,
            LearnedPointCount = pref.LearnedCurvePoints.Count
        };
    }

    private static string FirstNonEmpty(params string?[] candidates)
    {
        foreach (string? candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                return candidate.Trim();
            }
        }

        return "Display";
    }

    private static string? CleanGenericMonitorDescription(string? desc)
    {
        if (string.IsNullOrWhiteSpace(desc))
        {
            return null;
        }

        string trimmed = desc.Trim();
        if (trimmed.Equals("Generic PnP Monitor", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("Generic Non-PnP Monitor", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return trimmed;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _changeListener?.Dispose();

        List<MonitorBinding> snapshot;
        lock (_bindingsLock)
        {
            snapshot = _bindings;
            _bindings = new List<MonitorBinding>();
        }

        foreach (var b in snapshot)
        {
            b.Dispose();
        }

        _refreshGate.Dispose();
    }
}
