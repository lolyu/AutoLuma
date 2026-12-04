using System.Runtime.InteropServices;
using System.Windows.Interop;
using static AutoLuma.Services.Display.DisplayNativeMethods;

namespace AutoLuma.Services.Display;

/// <summary>
/// Hidden top-level Win32 window that listens for monitor hot-plug, display topology changes,
/// and system resume / monitor wake events.
/// </summary>
internal sealed class DisplayChangeListener : IDisposable
{
    private readonly HwndSource _hwndSource;
    private readonly IntPtr _deviceNotifyHandle;
    private readonly IntPtr _powerNotifyHandle;
    private readonly Timer _debounceTimer;
    private readonly Timer _resumeTimer;
    private bool _disposed;

    public event EventHandler? DisplayEnvironmentChanged;
    public event EventHandler? SystemResumed;

    public DisplayChangeListener()
    {
        var parameters = new HwndSourceParameters("AutoLumaDisplayListener")
        {
            Width = 0,
            Height = 0,
            PositionX = -32000,
            PositionY = -32000,
            WindowStyle = 0x00000000 // Invisible top-level window so WM_DISPLAYCHANGE broadcasts arrive.
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _debounceTimer = new Timer(_ => OnDebouncedChange(), null, Timeout.Infinite, Timeout.Infinite);
        _resumeTimer = new Timer(_ => OnDebouncedResume(), null, Timeout.Infinite, Timeout.Infinite);

        var dbi = new DEV_BROADCAST_DEVICEINTERFACE
        {
            dbcc_size = Marshal.SizeOf<DEV_BROADCAST_DEVICEINTERFACE>(),
            dbcc_devicetype = DBT_DEVTYP_DEVICEINTERFACE,
            dbcc_classguid = GUID_DEVINTERFACE_MONITOR
        };

        IntPtr buffer = Marshal.AllocHGlobal(dbi.dbcc_size);
        try
        {
            Marshal.StructureToPtr(dbi, buffer, false);
            _deviceNotifyHandle = RegisterDeviceNotification(_hwndSource.Handle, buffer, DEVICE_NOTIFY_WINDOW_HANDLE);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }

        Guid displayStateGuid = GUID_CONSOLE_DISPLAY_STATE;
        _powerNotifyHandle = RegisterPowerSettingNotification(
            _hwndSource.Handle,
            ref displayStateGuid,
            DEVICE_NOTIFY_WINDOW_HANDLE);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (msg)
        {
            case WM_DISPLAYCHANGE:
                ScheduleNotification();
                break;

            case WM_DEVICECHANGE:
                int eventType = wParam.ToInt32();
                if (eventType is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE or DBT_DEVNODES_CHANGED)
                {
                    ScheduleNotification();
                }
                break;

            case WM_POWERBROADCAST:
                int powerEvent = wParam.ToInt32();
                if (powerEvent is PBT_APMRESUMEAUTOMATIC or PBT_APMRESUMESUSPEND)
                {
                    ScheduleNotification(delayMs: 2000);
                    ScheduleResume(delayMs: 3000);
                }
                else if (powerEvent == PBT_POWERSETTINGCHANGE && lParam != IntPtr.Zero)
                {
                    var setting = Marshal.PtrToStructure<POWERBROADCAST_SETTING>(lParam);
                    if (setting.PowerSetting == GUID_CONSOLE_DISPLAY_STATE && setting.Data == 1)
                    {
                        // Display turned back on after idle sleep.
                        ScheduleNotification(delayMs: 1500);
                        ScheduleResume(delayMs: 2500);
                    }
                }
                break;
        }

        return IntPtr.Zero;
    }

    private void ScheduleNotification(int delayMs = 1200)
    {
        if (!_disposed)
        {
            _debounceTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    private void ScheduleResume(int delayMs = 2500)
    {
        if (!_disposed)
        {
            _resumeTimer.Change(delayMs, Timeout.Infinite);
        }
    }

    private void OnDebouncedChange()
    {
        if (!_disposed)
        {
            DisplayEnvironmentChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void OnDebouncedResume()
    {
        if (!_disposed)
        {
            SystemResumed?.Invoke(this, EventArgs.Empty);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _debounceTimer.Dispose();
        _resumeTimer.Dispose();

        if (_deviceNotifyHandle != IntPtr.Zero)
        {
            UnregisterDeviceNotification(_deviceNotifyHandle);
        }

        if (_powerNotifyHandle != IntPtr.Zero)
        {
            UnregisterPowerSettingNotification(_powerNotifyHandle);
        }

        _hwndSource.RemoveHook(WndProc);
        _hwndSource.Dispose();
    }
}
