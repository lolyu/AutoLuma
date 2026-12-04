using System.Drawing;
using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using AutoLuma.Models;
using Forms = System.Windows.Forms;

namespace AutoLuma.UI;

internal sealed class TrayIconManager : IDisposable
{
    private readonly Forms.NotifyIcon _notifyIcon;
    private readonly Forms.ContextMenuStrip _contextMenu;
    private readonly Forms.ToolStripMenuItem _manualItem;
    private readonly Forms.ToolStripMenuItem _daylightItem;
    private readonly Forms.ToolStripMenuItem _cameraItem;
    private readonly Forms.ToolStripMenuItem _sampleNowItem;

    private Icon? _currentIcon;
    private bool _disposed;

    public event EventHandler? ToggleFlyoutRequested;
    public event EventHandler<BrightnessMode>? ModeSelected;
    public event EventHandler? SampleOrRefreshRequested;
    public event EventHandler? RefreshMonitorsRequested;
    public event EventHandler? SettingsRequested;
    public event EventHandler? ExitRequested;

    public TrayIconManager()
    {
        _contextMenu = new Forms.ContextMenuStrip();

        _manualItem = new Forms.ToolStripMenuItem("Manual Mode");
        _manualItem.Click += (_, _) => ModeSelected?.Invoke(this, BrightnessMode.Manual);

        _daylightItem = new Forms.ToolStripMenuItem("Daylight & Weather Mode");
        _daylightItem.Click += (_, _) => ModeSelected?.Invoke(this, BrightnessMode.Daylight);

        _cameraItem = new Forms.ToolStripMenuItem("Camera Ambient Mode");
        _cameraItem.Click += (_, _) => ModeSelected?.Invoke(this, BrightnessMode.Camera);

        _sampleNowItem = new Forms.ToolStripMenuItem("Update Auto Brightness Now");
        _sampleNowItem.Click += (_, _) => SampleOrRefreshRequested?.Invoke(this, EventArgs.Empty);

        var refreshDisplaysItem = new Forms.ToolStripMenuItem("Refresh Displays");
        refreshDisplaysItem.Click += (_, _) => RefreshMonitorsRequested?.Invoke(this, EventArgs.Empty);

        var settingsItem = new Forms.ToolStripMenuItem("Settings...");
        settingsItem.Click += (_, _) => SettingsRequested?.Invoke(this, EventArgs.Empty);

        var exitItem = new Forms.ToolStripMenuItem("Exit AutoLuma");
        exitItem.Click += (_, _) => ExitRequested?.Invoke(this, EventArgs.Empty);

        _contextMenu.Items.AddRange(new Forms.ToolStripItem[]
        {
            _manualItem,
            _daylightItem,
            _cameraItem,
            new Forms.ToolStripSeparator(),
            _sampleNowItem,
            refreshDisplaysItem,
            new Forms.ToolStripSeparator(),
            settingsItem,
            exitItem
        });

        _notifyIcon = new Forms.NotifyIcon
        {
            Text = "AutoLuma",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };

        _notifyIcon.MouseUp += (_, e) =>
        {
            if (e.Button == Forms.MouseButtons.Left)
            {
                ToggleFlyoutRequested?.Invoke(this, EventArgs.Empty);
            }
        };

        UpdateState(BrightnessMode.Manual, null, lightTaskbar: false);
    }

    public void UpdateState(BrightnessMode mode, int? avgBrightness, bool lightTaskbar)
    {
        if (_disposed)
        {
            return;
        }

        _manualItem.Checked = mode == BrightnessMode.Manual;
        _daylightItem.Checked = mode == BrightnessMode.Daylight;
        _cameraItem.Checked = mode == BrightnessMode.Camera;

        _sampleNowItem.Visible = mode != BrightnessMode.Manual;
        _sampleNowItem.Text = mode == BrightnessMode.Camera
            ? "Sample Camera Now"
            : "Refresh Daylight & Weather Now";

        string modeLabel = mode switch
        {
            BrightnessMode.Daylight => "Daylight",
            BrightnessMode.Camera => "Camera",
            _ => "Manual"
        };

        string tooltip = avgBrightness.HasValue
            ? $"AutoLuma • {modeLabel} ({avgBrightness.Value}%)"
            : $"AutoLuma • {modeLabel}";
        _notifyIcon.Text = tooltip.Length > 63 ? tooltip[..63] : tooltip;

        var nextIcon = RenderTrayIcon(mode, lightTaskbar);
        var prevIcon = _currentIcon;
        _currentIcon = nextIcon;
        _notifyIcon.Icon = nextIcon;
        prevIcon?.Dispose();
    }

    private static Icon RenderTrayIcon(BrightnessMode mode, bool lightTaskbar)
    {
        using var bmp = new Bitmap(32, 32);
        using var g = Graphics.FromImage(bmp);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.Clear(Color.Transparent);

        Color fg = lightTaskbar ? Color.FromArgb(24, 28, 38) : Color.FromArgb(245, 247, 252);
        using var pen = new Pen(fg, 2.4f) { StartCap = LineCap.Round, EndCap = LineCap.Round };
        using var brush = new SolidBrush(fg);

        float cx = 16f;
        float cy = 16f;

        // Draw crisp sun emblem (center disk + 8 rays).
        g.FillEllipse(brush, cx - 5.5f, cy - 5.5f, 11f, 11f);
        for (int i = 0; i < 8; i++)
        {
            double angle = i * Math.PI / 4.0;
            float x1 = cx + (float)(Math.Cos(angle) * 9.0);
            float y1 = cy + (float)(Math.Sin(angle) * 9.0);
            float x2 = cx + (float)(Math.Cos(angle) * 13.0);
            float y2 = cy + (float)(Math.Sin(angle) * 13.0);
            g.DrawLine(pen, x1, y1, x2, y2);
        }

        // Mode indicator badge in bottom-right corner for active auto modes.
        if (mode != BrightnessMode.Manual)
        {
            Color badgeColor = mode == BrightnessMode.Daylight
                ? Color.FromArgb(245, 158, 11) // Warm amber for Daylight
                : Color.FromArgb(52, 211, 153); // Emerald for Camera

            using var halo = new SolidBrush(lightTaskbar ? Color.White : Color.FromArgb(24, 24, 30));
            using var badge = new SolidBrush(badgeColor);
            g.FillEllipse(halo, 19, 19, 12, 12);
            g.FillEllipse(badge, 21, 21, 8, 8);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using var temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _notifyIcon.Visible = false;
        _notifyIcon.Dispose();
        _contextMenu.Dispose();
        _currentIcon?.Dispose();
    }
}
